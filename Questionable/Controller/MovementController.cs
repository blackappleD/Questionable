using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc.Exceptions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using Questionable.Controller.Steps.Movement;
using Questionable.Model.Common;
using Questionable.Model.Common.Converter;
using Questionable.Model.Questing;
namespace Questionable.Controller;

// TODO: refactor — heavy nesting (33 lines indented ≥6 levels, max indent 8 levels).
[RegisterSingleton]
internal sealed class MovementController
(
    NavmeshIpc navmeshIpc,
    IClientState clientState,
    GameFunctions gameFunctions,
    ChatFunctions chatFunctions,
    ICondition condition,
    MovementOverrideController movementOverrideController,
    IObjectTable objectTable,
    AetheryteData aetheryteData,
    ICommandManager commandManager,
    IChatGui chatGui,
    IFramework framework,
    Lazy<QuestController> questController,
    Configuration configuration,
    ILogger<MovementController> logger,
    IGameInteropProvider gameInteropProvider) : IDisposable
{
    public const float DefaultVerticalInteractionDistance = 1.95f;
    private const int MaxPartialFollowupAttempts = 4;
    private const float PartialFollowupTimeoutSeconds = 20f;
    private const float DirectShortRangeMaxDistance = 12f;
    private const float DirectDropDownMaxDistance = 120f;
    private const int MaxDropDownAttempts = 3;

    private CancellationTokenSource? _cancellationTokenSource;
    private Task<List<Vector3>>? _pathfindTask;
    private readonly DirectMovementRunner _directMovement =
        new(gameInteropProvider, objectTable, condition);

    private bool _partialInProgress;
    private int _partialFollowupAttempts;
    private DateTime _partialFollowupDeadline;
    private bool _directFallbackUsed;
    private bool _dropDownFallbackActive;
    private int _dropDownAttempts;
    public ICommandManager CommandManager { get; } = commandManager;

    public bool IsNavmeshReady
    {
        get
        {
            try
            {
                return navmeshIpc.IsReady();
            }
            catch (IpcNotReadyError)
            {
                return false;
            }
        }
    }

    public bool IsPathRunning
    {
        get
        {
            try
            {
                return navmeshIpc.IsPathRunning || _directMovement.IsActive ||
                       (_partialInProgress && Destination != null);
            }
            catch (IpcNotReadyError)
            {
                return _directMovement.IsActive;
            }
        }
    }

    public bool IsPathfinding => _pathfindTask is { IsCompleted: false } || _navmeshRetryTimeout != null;
    public string NavmeshPluginName => navmeshIpc.InternalName;
    public DestinationData? Destination { get; set; }
    public DateTime MovementStartedAt { get; private set; } = DateTime.Now;
    public int BuiltNavmeshPercent => navmeshIpc.GetBuildProgress();
    private DateTime? _landAndRetryTimeout;
    private DateTime? _navmeshRetryTimeout;
    private DestinationData? _previousDestinationData;

    public void Dispose() => IpcInvoke.TryOnFrameworkThread(framework, () =>
    {
        Stop();
        _directMovement.Dispose();
    }, logger);

    public void Update()
    {
        _directMovement.Update();
        if (_directMovement.HasFailed)
        {
            string failureReason = _directMovement.FailureReason ?? "Direct movement failed";
            if (_dropDownFallbackActive && Destination != null && !Destination.IsFlying)
            {
                // We walked towards a lower destination to drop off a ledge that the navmesh does not connect.
                // If we did not make it (blocked / timed out), try pathfinding again from wherever we ended up.
                _dropDownFallbackActive = false;
                logger.LogInformation(
                    "Walking towards the lower destination did not reach it ({Reason}); retrying pathfinding from the current position",
                    failureReason);
                _directMovement.Stop();
                NavigateTo(Destination);
                return;
            }

            if (Destination?.TolerateDirectMovementFailure == true)
            {
                // Jump() only uses direct movement to get closer to the jump destination; the jump action itself
                // is what matters, so getting stuck here should not abort the whole quest.
                logger.LogWarning("Direct movement ended without reaching {Destination}: {Reason}; continuing",
                    Destination.Position, failureReason);
                Stop();
                return;
            }

            if (Destination is { FallbackWaypoints: { Count: > 0 } fallbackWaypoints })
            {
                Vector3 destinationPosition = Destination.Position;
                logger.LogWarning(
                    "Direct movement failed: {Reason}; trying fallback route with {Count} waypoints to {Destination}",
                    failureReason, fallbackWaypoints.Count, destinationPosition);
                Destination = Destination with { FallbackWaypoints = null };
                StartDirectMovement([.. fallbackWaypoints, destinationPosition], Destination.IsFlying,
                    GetFinalTolerance(Destination), TimeSpan.FromSeconds(30));
                return;
            }

            logger.LogWarning("Direct movement failed: {Reason}", failureReason);
            Stop();
            throw new PathfindingFailedException(failureReason);
        }

        if (_dropDownFallbackActive && !_directMovement.IsActive)
            _dropDownFallbackActive = false;

        if (_directMovement.UserInterrupted)
        {
            logger.LogInformation("Direct movement interrupted by user input");
            Stop();
            return;
        }

        if (_landAndRetryTimeout != null && _previousDestinationData != null)
        {
            if (condition[ConditionFlag.InFlight])
            {
                if (DateTime.Now > _landAndRetryTimeout)
                {
                    Stop();
                    throw new PathfindingFailedException("Land-and-retry timed out, still InFlight");
                }
                return;
            }

            var retry = _previousDestinationData;
            _previousDestinationData = null;
            _landAndRetryTimeout = null;
            NavigateTo(retry);
            return;
        }
        if (_navmeshRetryTimeout != null && _previousDestinationData != null)
        {
            if (!IsNavmeshReady)
            {
                if (DateTime.Now > _navmeshRetryTimeout)
                {
                    Stop();
                    throw new PathfindingFailedException("Timed out waiting for navmesh to be ready");
                }
                return;
            }

            logger.LogInformation("Navmesh is ready, retrying pathfinding");
            var retry = _previousDestinationData;
            _previousDestinationData = null;
            _navmeshRetryTimeout = null;
            NavigateTo(retry);
            return;
        }
        if (_pathfindTask != null && Destination != null)
        {
            if (_pathfindTask.IsCompletedSuccessfully)
            {
                List<Vector3> pathfindResult = _pathfindTask.Result;
                logger.LogInformation("Pathfinding complete, got {Count} points", pathfindResult.Count);
                if (pathfindResult.Count == 0)
                {
                    if (!Destination.IsFlying && condition[ConditionFlag.InFlight])
                    {
                        chatGui.Print(_LF("{0} was not able to find a path. Attempting to land, then trying again.",
                            navmeshIpc.InternalName),
                            CommandHandler.MessageTag, CommandHandler.TagColor);
                        _previousDestinationData = Destination;
                        _landAndRetryTimeout = DateTime.Now.AddSeconds(10);
                        ResetPathfinding();
                        LandExecutor.TryLanding();
                        return;
                    }

                    Vector3? fallbackPlayerPos = objectTable[0]?.Position;
                    if (navmeshIpc.InternalName == "Navex" && !Destination.IsFlying && !_directFallbackUsed &&
                        fallbackPlayerPos != null &&
                        Vector3.Distance(fallbackPlayerPos.Value, Destination.Position) <= DirectShortRangeMaxDistance)
                    {
                        _directFallbackUsed = true;
                        logger.LogInformation(
                            "Navex pathfinding failed for nearby target {Destination}; trying short-range direct movement",
                            Destination.Position);
                        ResetPathfinding();
                        StartDirectMovement([Destination.Position], fly: false, GetFinalTolerance(Destination),
                            TimeSpan.FromSeconds(12));
                        return;
                    }

                    // The destination can be on a different height layer (e.g. a target circle below a cliff that is
                    // only reachable by jumping up, so the navmesh does not connect the two). Navex then finds no
                    // route at all. Walk directly towards the lower destination so we drop down, then pathfind again.
                    if (navmeshIpc.InternalName == "Navex" && !Destination.IsFlying && fallbackPlayerPos != null &&
                        fallbackPlayerPos.Value.Y - Destination.Position.Y > Destination.VerticalStopDistance &&
                        fallbackPlayerPos.Value.DistanceTo_XZ(Destination.Position) <= DirectDropDownMaxDistance &&
                        _dropDownAttempts < MaxDropDownAttempts)
                    {
                        _dropDownAttempts++;
                        _dropDownFallbackActive = true;
                        logger.LogInformation(
                            "No navmesh path to lower destination {Destination} ({Height:F1} yalms below); walking towards it to drop down (attempt {Attempt}/{Max})",
                            Destination.Position, fallbackPlayerPos.Value.Y - Destination.Position.Y,
                            _dropDownAttempts, MaxDropDownAttempts);
                        ResetPathfinding();
                        StartDirectMovement([Destination.Position], fly: false, GetFinalTolerance(Destination),
                            TimeSpan.FromSeconds(15));
                        return;
                    }

                    Stop();
                    throw new PathfindingFailedException("Pathfinding complete, got 0 points");
                }

                List<Vector3> navPoints = pathfindResult.Skip(1).ToList();
                _dropDownAttempts = 0;
                Vector3 start = objectTable[0]?.Position ?? navPoints[0];
                if (Destination.IsFlying && !condition[ConditionFlag.InFlight] && condition[ConditionFlag.Mounted])
                {
                    if (IsOnFlightPath(start) || navPoints.Any(IsOnFlightPath))
                    {
                        unsafe
                        {
                            ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
                        }
                    }
                }
                //if (Destination.IsFlying && navPoints.Count > 0 && navmeshIpc.GetPointOnFloor(navPoints[^1], unlandable: false) == null)
                //{
                //    var floorPoint = navmeshIpc.GetPointOnFloor(navPoints[^1], unlandable: false, range: 3f);
                //    if (floorPoint != null)
                //    {
                //        navPoints[^1] = floorPoint.Value;
                //        Destination = Destination with { Position = floorPoint.Value, StopDistance = 0.25f };
                //    }
                //    else
                //        logger.LogDebug("Could not find floorPoint");
                //}

                if (!Destination.IsFlying)
                {
                    (navPoints, bool recalculateNavmesh) = movementOverrideController.AdjustPath(navPoints);
                    if (recalculateNavmesh && Destination.ShouldRecalculateNavmesh())
                    {
                        Destination.NavmeshCalculations++;
                        Destination.PartialRoute.AddRange(navPoints);
                        logger.LogInformation("Running navmesh recalculation with fudged point ({From} to {To})",
                            navPoints[^1], Destination.Position);

                        _cancellationTokenSource = new();
                        _cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(30));
                        _pathfindTask =
                            navmeshIpc.Pathfind(navPoints[^1], Destination.Position, Destination.IsFlying,
                                _cancellationTokenSource.Token);
                        return;
                    }
                }

                navPoints = Destination.PartialRoute.Concat(navPoints).ToList();
                logger.LogInformation("Navigating via route (XZ:{Distance}) [{Route}]",
                    navPoints[0].DistanceTo_XZ(navPoints[^1]),
                    string.Join(" → ", pathfindResult.Select(x => x.ToString("G5", CultureInfo.InvariantCulture))));

                _partialInProgress = navmeshIpc.LastPathfindWasPartial;
                if (_partialInProgress)
                {
                    _partialFollowupAttempts = 0;
                    _partialFollowupDeadline = DateTime.UtcNow.AddSeconds(PartialFollowupTimeoutSeconds);
                    logger.LogInformation(
                        "Following partial {Plugin} route to closest reachable point before final approach to {Destination}",
                        navmeshIpc.InternalName, Destination.Position);
                }

                navmeshIpc.MoveTo(navPoints, Destination.IsFlying);
                MovementStartedAt = DateTime.Now;

                ResetPathfinding();
            }
            else if (_pathfindTask.IsCompleted)
            {
                string error = "Unable to complete pathfinding task";
                logger.LogWarning(_pathfindTask.Exception, error);
                //_commandManager.ProcessCommand("/vnav rebuild");
                if (!IsNavmeshReady)
                {
                    WaitForNavmeshThenRetry();
                    return;
                }

                ResetPathfinding();
                throw new PathfindingFailedException(error);
            }
        }

        if (questController.Value.IsQuestingStopped)
        {
            // if (EzThrottler.Throttle("qstwouldhavejumpedin", 5000))
            //     logger.LogDebug("Questionable would have jumped in here to do something, but decided against it.");
            return;
        }

        if (_partialInProgress && Destination != null && _pathfindTask == null &&
            !navmeshIpc.IsPathRunning && !_directMovement.IsActive &&
            DateTime.Now - MovementStartedAt > TimeSpan.FromSeconds(1.5))
        {
            Vector3? playerPos = objectTable[0]?.Position;
            if (playerPos != null && IsWithinDestinationStop(playerPos.Value))
            {
                Stop();
                return;
            }

            if (_partialFollowupAttempts >= MaxPartialFollowupAttempts || DateTime.UtcNow > _partialFollowupDeadline)
            {
                logger.LogWarning("Could not reach destination {Destination} after partial {Plugin} route",
                    Destination.Position, navmeshIpc.InternalName);
                Stop();
                throw new PathfindingFailedException("Partial route follow-up did not reach destination");
            }

            _partialFollowupAttempts++;
            logger.LogInformation("Continuing from partial endpoint toward {Destination} directly (attempt {Attempt}/{Max})",
                Destination.Position, _partialFollowupAttempts, MaxPartialFollowupAttempts);
            StartDirectMovement([Destination.Position], Destination.IsFlying, GetFinalTolerance(Destination),
                TimeSpan.FromSeconds(12));
        }

        if (IsPathRunning && Destination != null)
        {
            if (gameFunctions.IsLoadingScreenVisible())
            {
                logger.LogInformation("Stopping movement, loading screen visible");
                Stop();
                return;
            }

            // Diving uses a flying route even without a mount. Restarting it as ground movement would
            // request another flying route while the player is still underwater.
            if (Destination is { IsFlying: true } && !condition[ConditionFlag.Diving] &&
                condition[ConditionFlag.Swimming])
            {
                logger.LogInformation("Flying but swimming, restarting as non-flying path...");
                Restart(Destination);
                return;
            }

            if (Destination is { IsFlying: true } && !condition[ConditionFlag.Diving] &&
                !condition[ConditionFlag.Mounted])
            {
                logger.LogInformation("Flying but not mounted, restarting as non-flying path...");
                Restart(Destination);
                return;
            }

            Vector3 localPlayerPosition = objectTable[0]?.Position ?? Vector3.Zero;
            if (Destination.MovementType == EMovementType.Landing)
            {
                if (!condition[ConditionFlag.InFlight])
                    Stop();
            }
            else if (IsWithinDestinationStop(localPlayerPosition))
            {
                Stop();
            }
            else if (!_directMovement.IsActive)
            {
                List<Vector3> navPoints = navmeshIpc.GetWaypoints();
                Vector3? start = objectTable[0]?.Position;
                if (start != null)
                {
                    if (Destination.ShouldRecalculateNavmesh() && RecalculateNavmesh(navPoints, start.Value))
                        return;

                    if (!Destination.IsFlying && !condition[ConditionFlag.Mounted] &&
                        !gameFunctions.HasStatusPreventingSprint() && Destination.CanSprint)
                        TriggerSprintIfNeeded(navPoints, start.Value);
                }
            }
        }
    }

    private bool IsWithinDestinationStop(Vector3 localPlayerPosition)
    {
        if (Destination == null ||
            (localPlayerPosition - Destination.Position).Length() >= Destination.StopDistance)
            return false;

        if (localPlayerPosition.Y - Destination.Position.Y <= Destination.VerticalStopDistance)
            return true;

        if (Destination.DataId == null)
            return false;

        IGameObject? gameObject = gameFunctions.FindObjectByDataId(Destination.DataId.Value);
        if (gameObject is ICharacter or IEventObj)
            return Math.Abs(localPlayerPosition.Y - gameObject.Position.Y) < DefaultVerticalInteractionDistance;

        if (gameObject is { ObjectKind: ObjectKind.Aetheryte })
        {
            if (AetheryteConverter.IsLargeAetheryte((EAetheryteLocation)Destination.DataId))
                return true;

            // aethernet shard
            return Math.Abs(localPlayerPosition.Y - gameObject.Position.Y) < DefaultVerticalInteractionDistance;
        }

        return true;
    }

    private void StartDirectMovement(List<Vector3> waypoints, bool fly, float finalTolerance, TimeSpan timeout)
    {
        navmeshIpc.Stop();
        _directMovement.Start(waypoints, fly, finalTolerance, timeout);
        MovementStartedAt = DateTime.Now;
    }

    private static float GetFinalTolerance(DestinationData destination) =>
        Math.Clamp(destination.StopDistance * 0.5f, 0.15f, 0.5f);

    private void Restart(DestinationData destination)
    {
        Stop();

        NavigationOptions options = new()
        {
            StopDistance = destination.StopDistance,
            VerticalStopDistance = destination.VerticalStopDistance,
        };
        if (destination.UseNavmesh)
            NavigateTo(EMovementType.None, destination.DataId, destination.Position, options);
        else
            NavigateTo(EMovementType.None, destination.DataId, [destination.Position], options);
    }

    private bool IsOnFlightPath(Vector3 p)
    {
        Vector3? pointOnFloor = navmeshIpc.GetPointOnFloor(p, unlandable: true);
        return pointOnFloor != null && Math.Abs(pointOnFloor.Value.Y - p.Y) > 0.5f;
    }

    [MemberNotNull(nameof(Destination))]
    private void PrepareNavigation(EMovementType type, uint? dataId, Vector3 to, NavigationOptions options, bool useNavmesh)
    {
        ResetPathfinding();
        _directMovement.Stop();
        _partialInProgress = false;
        _partialFollowupAttempts = 0;
        _directFallbackUsed = false;
        _dropDownFallbackActive = false;
        if (Destination == null || Vector3.Distance(Destination.Position, to) > 0.5f)
            _dropDownAttempts = 0;

        // a new destination supersedes any pending retry
        _previousDestinationData = null;
        _landAndRetryTimeout = null;
        _navmeshRetryTimeout = null;

        if (InputManager.IsAutoRunning())
        {
            logger.LogInformation("Turning off auto-move");
            chatFunctions.ExecuteCommand("/automove off");
        }

        Destination = new(type, dataId, to,
            options.StopDistance ?? (QuestStep.DefaultStopDistance - 0.2f),
            options.Fly, options.Sprint,
            options.VerticalStopDistance ?? DefaultVerticalInteractionDistance,
            options.Land, useNavmesh)
        {
            TolerateDirectMovementFailure = options.TolerateDirectMovementFailure,
            FallbackWaypoints = options.FallbackWaypoints,
        };
        MovementStartedAt = DateTime.MaxValue;
    }

    /// <summary>
    /// Unpacks DestinationData params to simplify building new nav options
    /// </summary>
    /// <param name="destination">a previous DestinationData instance</param>
    public void NavigateTo(DestinationData destination) =>
        NavigateTo(destination.MovementType, destination.DataId, destination.Position, NavigationOptions.FromDestinationData(destination));

    public void NavigateTo(EMovementType type, uint? dataId, Vector3 to, NavigationOptions options)
    {
        bool fly = options.Fly || condition[ConditionFlag.Diving];
        if (fly && options.Land)
            to = to with { Y = to.Y + 2.6f };

        NavigationOptions effective = options with { Fly = fly };
        PrepareNavigation(type, dataId, to, effective, useNavmesh: true);
        logger.LogInformation("Pathfinding to {Destination}", Destination);

        // right after a territory change, vnavmesh may still be loading the new mesh and rejects any query
        if (!IsNavmeshReady)
        {
            WaitForNavmeshThenRetry();
            return;
        }

        Destination.NavmeshCalculations++;
        _cancellationTokenSource = new();
        _cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(30));

        Vector3? playerPosition = objectTable[0]?.Position;
        if (playerPosition == null)
        {
            logger.LogWarning("Cannot pathfind: local player object not available");
            ResetPathfinding();
            return;
        }

        if (!fly && Vector3.Distance(playerPosition.Value, to) < Destination.StopDistance &&
            MathF.Abs(playerPosition.Value.Y - to.Y) <= Destination.VerticalStopDistance)
        {
            logger.LogInformation("Already within stop distance of {Destination}, skipping pathfinding", Destination);
            MovementStartedAt = DateTime.Now;
            return;
        }

        Vector3 startPosition = playerPosition.Value;
        if (fly && aetheryteData.CalculateDistance(startPosition, clientState.TerritoryType,
            EAetheryteLocation.CoerthasCentralHighlandsCampDragonhead) < 11f)
        {
            startPosition = startPosition with { Y = startPosition.Y + 1f };
            logger.LogInformation("Using modified start position for flying pathfinding: {StartPosition}",
                startPosition.ToString("G5", CultureInfo.InvariantCulture));
        }
        else if (fly)
            // other positions have a (lesser) chance of starting from underground too, in which case pathfinding takes
            // >10 seconds and gets stuck trying to go through the ground.
            // only for flying; as walking uses a different algorithm
            startPosition = startPosition with { Y = startPosition.Y + 0.2f };

        _pathfindTask =
            navmeshIpc.Pathfind(startPosition, to, fly, _cancellationTokenSource.Token);
    }

    public void NavigateTo(EMovementType type, uint? dataId, List<Vector3> to, NavigationOptions options)
    {
        if (to.Count == 0)
            return;

        bool fly = options.Fly || condition[ConditionFlag.Diving];
        if (fly && options.Land)
            to[^1] = to[^1] with { Y = to[^1].Y + 2.6f };

        NavigationOptions effective = options with { Fly = fly };
        PrepareNavigation(type, dataId, to[^1], effective, useNavmesh: false);

        logger.LogInformation("Moving to {Destination}", Destination);
        if (navmeshIpc.InternalName == "Navex")
            StartDirectMovement(to, fly, GetFinalTolerance(Destination), TimeSpan.FromSeconds(20));
        else
            navmeshIpc.MoveTo(to, fly);
        MovementStartedAt = DateTime.Now;
    }

    private void WaitForNavmeshThenRetry()
    {
        logger.LogInformation("Navmesh is not ready, waiting before pathfinding to {Destination}", Destination);
        _previousDestinationData = Destination;
        _navmeshRetryTimeout ??= DateTime.Now.AddSeconds(30);
        ResetPathfinding();
    }

    public void ResetPathfinding()
    {
        if (_cancellationTokenSource != null)
        {
            try
            {
                _cancellationTokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _cancellationTokenSource.Dispose();
        }

        _pathfindTask = null;
    }

    private bool RecalculateNavmesh(List<Vector3> navPoints, Vector3 start)
    {
        if (Destination == null)
            throw new InvalidOperationException("Destination is null");

        if (DateTime.Now - MovementStartedAt <= TimeSpan.FromSeconds(5))
            return false;

        Vector3 nextWaypoint = navPoints.FirstOrDefault();
        if (nextWaypoint == default)
            return false;

        float distance = Vector2.Distance(new(start.X, start.Z),
            new(nextWaypoint.X, nextWaypoint.Z));
        if (Destination.LastWaypoint == null ||
            (Destination.LastWaypoint.Position - nextWaypoint).Length() > 0.1f ||
            gameFunctions.IsOccupied())
        {
            Destination.LastWaypoint = new(nextWaypoint)
            {
                Distance2DAtLastUpdate = distance,
                UpdatedAt = Environment.TickCount64
            };
            return false;
        }

        bool jumpWhenStuck = configuration.General.JumpWhenStuck;
        bool recalculatePathWhenStuck = configuration.General.RecalculatePathWhenStuck;
        if (!jumpWhenStuck && !recalculatePathWhenStuck)
            return false;

        if (Environment.TickCount64 - Destination.LastWaypoint.UpdatedAt > configuration.General.StuckDelayMs)
        {
            // check whether we've made any progress of any kind
            if (Math.Abs(distance - Destination.LastWaypoint.Distance2DAtLastUpdate) < 0.5f && !condition[ConditionFlag.WatchingCutscene])
            {
                int calculations = Destination.NavmeshCalculations;
                // with both enabled, jump on every 6th attempt and recalculate otherwise
                if (!recalculatePathWhenStuck || (jumpWhenStuck && calculations % 6 == 1))
                {
                    logger.LogWarning("Jumping to try and resolve navmesh problem (n = {Calculations})",
                        calculations);
                    unsafe
                    {
                        ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
                        Destination.NavmeshCalculations++;
                        Destination.LastWaypoint.UpdatedAt = Environment.TickCount64;
                    }
                }
                else
                {
                    logger.LogWarning("Recalculating navmesh (n = {Calculations})", calculations);
                    Restart(Destination);
                }

                Destination.NavmeshCalculations = calculations + 1;
                return true;
            }

            Destination.LastWaypoint.Distance2DAtLastUpdate = distance;
            Destination.LastWaypoint.UpdatedAt = Environment.TickCount64;
            return false;
        }

        return false;
    }

    private void TriggerSprintIfNeeded(IEnumerable<Vector3> navPoints, Vector3 start)
    {
        float actualDistance = 0;
        foreach (Vector3 end in navPoints)
        {
            actualDistance += (start - end).Length();
            start = end;
        }

        unsafe
        {
            // 70 is ~10 seconds of sprint
            float sprintDistance = 100f;

            // if we're in towns/event areas, jog is a neat fallback (if we're not already jogging,
            // if we're too close then sprinting will barely benefit us)
            if (!gameFunctions.HasStatus(EStatus.Jog) &&
                ((int)GameMain.Instance()->CurrentTerritoryIntendedUseId) is 0 or 7 or 13 or 14 or 15 or 19 or 23 or 29)
            {
                sprintDistance = 30f;
            }

            if (actualDistance > sprintDistance &&
                ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, 4) == 0)
            {
                logger.LogInformation("Triggering Sprint");
                ActionManager.Instance()->UseAction(ActionType.GeneralAction, 4);
            }
        }
    }

    public void Stop()
    {
        _directMovement.Stop();
        _partialInProgress = false;
        _dropDownFallbackActive = false;
        _dropDownAttempts = 0;
        navmeshIpc.Stop();
        ResetPathfinding();
        Destination = null;
        _previousDestinationData = null;
        _landAndRetryTimeout = null;
        _navmeshRetryTimeout = null;

        if (InputManager.IsAutoRunning())
        {
            logger.LogInformation("Turning off auto-move [stop]");
            chatFunctions.ExecuteCommand("/automove off");
        }
    }

    public sealed record DestinationData
    (
        EMovementType MovementType,
        uint? DataId,
        Vector3 Position,
        float StopDistance,
        bool IsFlying,
        bool CanSprint,
        float VerticalStopDistance,
        bool Land,
        bool UseNavmesh)
    {
        public int NavmeshCalculations { get; set; }
        public List<Vector3> PartialRoute { get; } = [];
        public LastWaypointData? LastWaypoint { get; set; }
        public bool TolerateDirectMovementFailure { get; init; }
        public IReadOnlyList<Vector3>? FallbackWaypoints { get; init; }

        public bool ShouldRecalculateNavmesh() => NavmeshCalculations < 10;
    }

    public sealed record LastWaypointData(Vector3 Position)
    {
        public long UpdatedAt { get; set; }
        public double Distance2DAtLastUpdate { get; set; }
    }

    /// <summary>
    ///     Bundles the optional knobs to <see cref="NavigateTo(EMovementType, uint?, Vector3, NavigationOptions)"/>
    ///     and its list-overload, replacing what used to be five trailing positional booleans/floats.
    /// </summary>
    public sealed record NavigationOptions
    {
        public bool Fly { get; init; }
        public bool Sprint { get; init; }
        public float? StopDistance { get; init; }
        public float? VerticalStopDistance { get; init; }
        public bool Land { get; init; }
        public bool TolerateDirectMovementFailure { get; init; }
        public IReadOnlyList<Vector3>? FallbackWaypoints { get; init; }
        public static NavigationOptions FromDestinationData(DestinationData destData) =>
            new()
            {
                Fly = destData.IsFlying,
                Sprint = destData.CanSprint,
                StopDistance = destData.StopDistance,
                VerticalStopDistance = destData.VerticalStopDistance,
                Land = destData.Land,
                TolerateDirectMovementFailure = destData.TolerateDirectMovementFailure,
                FallbackWaypoints = destData.FallbackWaypoints
            };
    }

    public sealed class PathfindingFailedException : Exception
    {
        public PathfindingFailedException()
        {
        }

        public PathfindingFailedException(string message)
            : base(message)
        {
        }

        public PathfindingFailedException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    ///     Follows explicit waypoints using movement input hooks instead of navmesh pathfinding, mirroring how
    ///     vnavmesh's Path.MoveTo follows a supplied point list without re-planning.
    /// </summary>
    private sealed unsafe class DirectMovementRunner : IDisposable
    {
        private delegate bool RMIWalkIsInputEnabledDelegate(void* self);

        private delegate void RMIWalkDelegate(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft,
            byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk);

        private delegate void RMIFlyDelegate(void* self, FlyInput* result);

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct FlyInput
        {
            [FieldOffset(0)] public float Forward;
            [FieldOffset(4)] public float Left;
            [FieldOffset(8)] public float Up;
            [FieldOffset(12)] public float Turn;
            [FieldOffset(16)] public float Rotation;
            [FieldOffset(20)] public byte DirectionReference;
            [FieldOffset(21)] public bool HasMovementInput;
        }

        private readonly IObjectTable _objectTable;
        private readonly ICondition _condition;
        private bool _legacyMoveMode;
        private readonly List<Vector3> _waypoints = [];

        [Signature("E8 ?? ?? ?? ?? 84 C0 75 10 38 43 3C")]
        private readonly RMIWalkIsInputEnabledDelegate _rmiWalkIsInputEnabled1 = null!;

        [Signature("E8 ?? ?? ?? ?? 84 C0 75 03 88 47 3F")]
        private readonly RMIWalkIsInputEnabledDelegate _rmiWalkIsInputEnabled2 = null!;

        [Signature("E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D", DetourName = nameof(RMIWalkDetour))]
        private readonly Hook<RMIWalkDelegate> _rmiWalkHook = null!;

        [Signature("E8 ?? ?? ?? ?? 0F B6 0D ?? ?? ?? ?? B8", DetourName = nameof(RMIFlyDetour))]
        private readonly Hook<RMIFlyDelegate> _rmiFlyHook = null!;

        private Vector3 _desiredPosition;
        private bool _fly;
        private bool _holdPosition;
        private float _finalTolerance = 0.2f;
        private float _bestWaypointDistance;
        private DateTime _lastProgressAtUtc;
        private DateTime _nextStuckJumpAtUtc;
        private DateTime _deadlineUtc;

        public DirectMovementRunner(IGameInteropProvider gameInteropProvider,
            IObjectTable objectTable, ICondition condition)
        {
            _objectTable = objectTable;
            _condition = condition;
            RefreshMoveMode();
            gameInteropProvider.InitializeFromAttributes(this);
        }

        private void RefreshMoveMode() =>
            _legacyMoveMode = Svc.GameConfig.UiControl.TryGetUInt("MoveMode", out uint moveMode) && moveMode == 1;

        public bool IsActive { get; private set; }
        public bool HasFailed { get; private set; }
        public string? FailureReason { get; private set; }
        public bool UserInterrupted { get; private set; }

        private bool Enabled
        {
            get => _rmiWalkHook.IsEnabled;
            set
            {
                if (value == _rmiWalkHook.IsEnabled)
                    return;

                if (value)
                {
                    _rmiWalkHook.Enable();
                    _rmiFlyHook.Enable();
                }
                else
                {
                    _rmiWalkHook.Disable();
                    _rmiFlyHook.Disable();
                }
            }
        }

        public void Start(List<Vector3> waypoints, bool fly, float finalTolerance, TimeSpan timeout)
        {
            Stop();
            if (waypoints.Count == 0)
                return;

            _waypoints.AddRange(waypoints);
            _fly = fly;
            _finalTolerance = finalTolerance;
            _desiredPosition = waypoints[0];
            _holdPosition = false;
            HasFailed = false;
            FailureReason = null;
            UserInterrupted = false;

            DateTime now = DateTime.UtcNow;
            _bestWaypointDistance = float.MaxValue;
            _lastProgressAtUtc = now;
            _nextStuckJumpAtUtc = now;
            _deadlineUtc = now.Add(timeout);
            RefreshMoveMode();

            IsActive = true;
            Enabled = true;
        }

        public void Stop()
        {
            Enabled = false;
            _waypoints.Clear();
            IsActive = false;
            _holdPosition = false;
            HasFailed = false;
            FailureReason = null;
            UserInterrupted = false;
        }

        public void Dispose()
        {
            Enabled = false;
            _rmiWalkHook.Dispose();
            _rmiFlyHook.Dispose();
        }

        public void Update()
        {
            if (!IsActive)
                return;

            IGameObject? player = _objectTable.LocalPlayer ?? _objectTable[0];
            if (player == null)
                return;

            bool advancedWaypoint = false;
            while (_waypoints.Count > 1 && Vector3.Distance(player.Position, _waypoints[0]) <= 0.8f)
            {
                _waypoints.RemoveAt(0);
                advancedWaypoint = true;
            }

            if (_waypoints.Count == 0)
            {
                Stop();
                return;
            }

            _desiredPosition = _waypoints[0];
            DateTime now = DateTime.UtcNow;
            float distance = Vector3.Distance(player.Position, _desiredPosition);
            _holdPosition = _waypoints.Count == 1 && distance <= _finalTolerance;

            if (advancedWaypoint)
            {
                _bestWaypointDistance = distance;
                _lastProgressAtUtc = now;
            }
            else if (distance < _bestWaypointDistance - 0.4f)
            {
                _bestWaypointDistance = distance;
                _lastProgressAtUtc = now;
            }

            if (now >= _deadlineUtc)
            {
                Fail("Direct movement timed out before reaching target");
                return;
            }

            if (!_holdPosition && !_fly && !_condition[ConditionFlag.InFlight] &&
                !_condition[ConditionFlag.Diving])
            {
                TimeSpan sinceProgress = now - _lastProgressAtUtc;
                if (sinceProgress > TimeSpan.FromSeconds(6))
                {
                    Fail("Direct movement stuck without making progress");
                    return;
                }

                if (sinceProgress > TimeSpan.FromSeconds(2) && now >= _nextStuckJumpAtUtc)
                {
                    ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
                    _nextStuckJumpAtUtc = now.AddSeconds(1.5);
                }
            }
        }

        private void Fail(string reason)
        {
            Stop();
            HasFailed = true;
            FailureReason = reason;
        }

        private static float NormalizeAngle(float r)
        {
            while (r < -MathF.PI)
                r += 2 * MathF.PI;
            while (r > MathF.PI)
                r -= 2 * MathF.PI;
            return r;
        }

        private void RMIWalkDetour(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft,
            byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk)
        {
            _rmiWalkHook.Original(self, sumLeft, sumForward, sumTurnLeft, haveBackwardOrStrafe, a6, bAdditiveUnk);
            if (!IsActive || _holdPosition)
                return;

            if (*sumLeft != 0f || *sumForward != 0f)
            {
                UserInterrupted = true;
                return;
            }

            bool movementAllowed = bAdditiveUnk == 0 &&
                                   _rmiWalkIsInputEnabled1(self) &&
                                   _rmiWalkIsInputEnabled2(self);
            if (!movementAllowed)
                return;

            IGameObject? player = _objectTable.LocalPlayer ?? _objectTable[0];
            if (player == null)
                return;

            float dx = _desiredPosition.X - player.Position.X;
            float dz = _desiredPosition.Z - player.Position.Z;
            if (dx * dx + dz * dz < 0.0004f)
                return;

            float dirH = MathF.Atan2(dx, dz);
            float refDir = player.Rotation;
            CameraManager* cameraManager = CameraManager.Instance();
            Camera* activeCamera = cameraManager != null ? cameraManager->GetActiveCamera() : null;
            bool useCameraReference = activeCamera != null &&
                (!_legacyMoveMode || activeCamera->ZoomMode != CameraZoomMode.FirstPerson);
            if (useCameraReference)
                refDir = activeCamera->DirH + MathF.PI;

            float relH = NormalizeAngle(dirH - refDir);
            *sumLeft = MathF.Sin(relH);
            *sumForward = MathF.Cos(relH);
            *haveBackwardOrStrafe = 0;
        }

        private void RMIFlyDetour(void* self, FlyInput* result)
        {
            _rmiFlyHook.Original(self, result);
            if (!IsActive || _holdPosition)
                return;

            if (result->Forward != 0f || result->Left != 0f || result->Up != 0f)
            {
                UserInterrupted = true;
                return;
            }

            if (_condition[ConditionFlag.BeingMoved] || _condition[ConditionFlag.WatchingCutscene])
                return;

            IGameObject? player = _objectTable.LocalPlayer ?? _objectTable[0];
            if (player == null)
                return;

            Vector3 dist = _desiredPosition - player.Position;
            if (dist.LengthSquared() < 0.0004f)
                return;

            Vector3 worldDir = Vector3.Normalize(dist);
            (float sinYaw, float cosYaw) = MathF.SinCos(player.Rotation);
            float localX = (worldDir.X * cosYaw) - (worldDir.Z * sinYaw);
            float localZ = (worldDir.X * sinYaw) + (worldDir.Z * cosYaw);
            Vector3 localDir = new(localX, worldDir.Y, localZ);

            result->DirectionReference = 0;
            result->HasMovementInput = false;
            result->Turn = 0f;

            float horizSq = (localDir.X * localDir.X) + (localDir.Z * localDir.Z);
            if (horizSq < 1e-8f)
            {
                result->Forward = 1f;
                result->Left = 0f;
                result->Up = 0f;
                result->Rotation = localDir.Y >= 0f ? -(MathF.PI * 0.5f) : MathF.PI * 0.5f;
                return;
            }

            float yzLen = MathF.Sqrt((localDir.Y * localDir.Y) + (localDir.Z * localDir.Z));
            if (yzLen <= 1e-5f)
            {
                result->Forward = 0f;
                result->Left = localDir.X >= 0f ? 1f : -1f;
                result->Up = 0f;
                result->Rotation = 1e-5f;
                return;
            }

            float forward = localDir.Z >= 0f ? yzLen : -yzLen;
            float pitch = forward > 0f ? MathF.Atan2(-localDir.Y, localDir.Z) : MathF.Atan2(localDir.Y, -localDir.Z);
            if (MathF.Abs(pitch) < 1e-5f)
                pitch = 1e-5f;

            result->Forward = forward;
            result->Left = localDir.X;
            result->Up = 0f;
            result->Rotation = pitch;
        }
    }
}
