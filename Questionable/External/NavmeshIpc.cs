using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using static Questionable.External.IPCUtils;
using NavexPlanInfo = (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction,
    System.Numerics.Vector3? Destination, System.Collections.Generic.List<System.Numerics.Vector3> Waypoints);
namespace Questionable.External;

[RegisterSingleton]
internal sealed class NavmeshIpc : Ipc
{
    private readonly Configuration _configuration;
    private readonly VNavmeshIpc _vnavmesh;
    private readonly NavexIpc _navex;

    public NavmeshIpc(
        IDalamudPluginInterface pluginInterface,
        Configuration configuration,
        ILogger<VNavmeshIpc> vnavmeshLogger,
        ILogger<NavexIpc> navexLogger)
    {
        _configuration = configuration;
        _vnavmesh = new(pluginInterface, vnavmeshLogger);
        _navex = new(pluginInterface, navexLogger);
    }

    private INavmeshIpc Current => _configuration.General.NavigationPlugin == Configuration.ENavigationPlugin.VNavmesh
        ? _vnavmesh
        : _navex;

    public override string InternalName => Current.InternalName;
    public override Version? GetVersion() => Current.GetVersion();
    public Version? Version => Current.Version;
    public override bool IsReady() => Current.IsReady();
    public bool IsPathRunning => Current.IsPathRunning;
    public bool LastPathfindWasPartial => Current.LastPathfindWasPartial;
    public bool IsSimpleMovePathfindInProgress => Current.IsSimpleMovePathfindInProgress;
    public void Stop() => Current.Stop();

    public Task<List<Vector3>> Pathfind(Vector3 localPlayerPosition, Vector3 targetPosition, bool fly,
        CancellationToken cancellationToken) =>
        Current.Pathfind(localPlayerPosition, targetPosition, fly, cancellationToken);

    public void MoveTo(List<Vector3> position, bool fly) => Current.MoveTo(position, fly);

    public Vector3? GetPointOnFloor(Lumina.Excel.Sheets.Level level) =>
        GetPointOnFloor(new Vector3(level.X, level.Y, level.Z), unlandable: false);

    public Vector3? GetPointOnFloor(Vector3 position, bool unlandable, float range = 0.2f) =>
        Current.GetPointOnFloor(position, unlandable, range);

    public bool SimplePathfindAndMoveTo(Vector3 destination, bool fly) =>
        Current.SimplePathfindAndMoveTo(destination, fly);

    public bool SimplePathfindAndMoveCloseTo(Vector3 destination, bool fly, float range) =>
        Current.SimplePathfindAndMoveCloseTo(destination, fly, range);

    public List<Vector3> GetWaypoints() => Current.GetWaypoints();
    public int GetBuildProgress() => Current.GetBuildProgress();

    internal interface INavmeshIpc
{
    string InternalName { get; }
    Version? Version { get; }
    bool IsPathRunning { get; }
    bool LastPathfindWasPartial { get; }
    bool IsSimpleMovePathfindInProgress { get; }
    Version? GetVersion();
    bool IsReady();
    void Stop();
    Task<List<Vector3>> Pathfind(Vector3 localPlayerPosition, Vector3 targetPosition, bool fly,
        CancellationToken cancellationToken);
    void MoveTo(List<Vector3> position, bool fly);
    Vector3? GetPointOnFloor(Vector3 position, bool unlandable, float range = 0.2f);
    bool SimplePathfindAndMoveTo(Vector3 destination, bool fly);
    bool SimplePathfindAndMoveCloseTo(Vector3 destination, bool fly, float range);
    List<Vector3> GetWaypoints();
    int GetBuildProgress();
}

    internal sealed class VNavmeshIpc(IDalamudPluginInterface pluginInterface, ILogger<VNavmeshIpc> logger)
    : Ipc, INavmeshIpc
{
    public override string InternalName => "vnavmesh";
    public override Version? GetVersion() => IPCSubscriber.Version(InternalName);
    public override bool IsReady() => IpcInvoke.SafeFunc(() => GetVersion() != null && _isNavReady.InvokeFunc(), fallback: false);
    private readonly ICallGateSubscriber<float> _buildProgress = pluginInterface.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress");
    private readonly ICallGateSubscriber<bool> _isNavReady = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
    private readonly ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> _navPathfind =
        pluginInterface.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>(
            "vnavmesh.Nav.PathfindCancelable");
    private readonly ICallGateSubscriber<bool> _pathIsRunning = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
    private readonly ICallGateSubscriber<List<Vector3>> _pathListWaypoints = pluginInterface.GetIpcSubscriber<List<Vector3>>("vnavmesh.Path.ListWaypoints");
    private readonly ICallGateSubscriber<List<Vector3>, bool, object> _pathMoveTo = pluginInterface.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");
    private readonly ICallGateSubscriber<float, object> _pathSetTolerance = pluginInterface.GetIpcSubscriber<float, object>("vnavmesh.Path.SetTolerance");
    private readonly ICallGateSubscriber<object> _pathStop = pluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> _queryPointOnFloor =
        pluginInterface.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor");
    private readonly ICallGateSubscriber<Vector3, bool, float, bool> _simpleMovePathfindAndMoveCloseTo =
        pluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");
    private readonly ICallGateSubscriber<Vector3, bool, bool> _simpleMovePathfindAndMoveTo =
        pluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
    private readonly ICallGateSubscriber<bool> _simpleMovePathfindInProgress =
        pluginInterface.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");

    public Version? Version
    {
        get
        {
            IExposedPlugin? plugin = pluginInterface.InstalledPlugins.FirstOrDefault(x =>
                x.InternalName == InternalName && x.IsLoaded);
            return plugin?.Version ?? null;
        }
    }

    public bool IsPathRunning => IpcInvoke.SafeFunc(() => _pathIsRunning.InvokeFunc(), fallback: false);

    public bool LastPathfindWasPartial => false;

    public bool IsSimpleMovePathfindInProgress =>
        IpcInvoke.SafeFunc(() => _simpleMovePathfindInProgress.InvokeFunc(), fallback: false);

    public void Stop()
    {
        if (Version == null)
            return;

        IpcInvoke.SafeAction(() => _pathStop.InvokeAction(), logger,
            "Could not stop navigating via navmesh {Version}", Version);
    }

    public Task<List<Vector3>> Pathfind(Vector3 localPlayerPosition, Vector3 targetPosition, bool fly,
        CancellationToken cancellationToken)
    {
        try
        {
            _pathSetTolerance.InvokeAction(0.25f);
            return _navPathfind.InvokeFunc(localPlayerPosition, targetPosition, fly, cancellationToken);
        }
        catch (IpcNotReadyError e)
        {
            logger.LogWarning(e, "Could not pathfind via navmesh {Version}", Version);
            return Task.FromException<List<Vector3>>(e);
        }
    }

    public void MoveTo(List<Vector3> position, bool fly)
    {
        Stop();
        IpcInvoke.SafeAction(() => _pathMoveTo.InvokeAction(position, fly), logger,
            "Could not move via navmesh {Version}", Version);
    }

    public Vector3? GetPointOnFloor(Lumina.Excel.Sheets.Level level) =>
        GetPointOnFloor(new Vector3(level.X, level.Y, level.Z), unlandable: false);

    public Vector3? GetPointOnFloor(Vector3 position, bool unlandable, float range = 0.2f) =>
        IpcInvoke.SafeFunc(() => _queryPointOnFloor.InvokeFunc(position, unlandable, range), fallback: null);

    public bool SimplePathfindAndMoveTo(Vector3 destination, bool fly)
    {
        if (!IsReady())
            return false;
        return IpcInvoke.SafeFunc(() => _simpleMovePathfindAndMoveTo.InvokeFunc(destination, fly), fallback: false,
            logger, "Could not SimplePathfindAndMoveTo {Version}", Version);
    }

    public bool SimplePathfindAndMoveCloseTo(Vector3 destination, bool fly, float range)
    {
        if (!IsReady())
            return false;
        return IpcInvoke.SafeFunc(() => _simpleMovePathfindAndMoveCloseTo.InvokeFunc(destination, fly, range), fallback: false,
            logger, "Could not SimplePathfindAndMoveCloseTo {Version}", Version);
    }

    public List<Vector3> GetWaypoints()
    {
        if (!IsPathRunning)
            return [];
        return IpcInvoke.SafeFunc<List<Vector3>>(() => _pathListWaypoints.InvokeFunc(), []);
    }

    public int GetBuildProgress() =>
        IpcInvoke.SafeFunc(() =>
        {
            float progress = _buildProgress.InvokeFunc();
            return progress < 0 ? 100 : (int)(progress * 100);
        }, 0);
}

    internal sealed class NavexIpc : Ipc, INavmeshIpc
{
    private const int Planning = 1;
    private const int Ready = 2;
    private const int Arrived = 5;
    private const int PlanFailed = 8;
    private const float MaxPartialEndpointDistance = 12f;

    private readonly ILogger<NavexIpc> _logger;
    private readonly object _syncRoot = new();
    private readonly ICallGateSubscriber<bool> _isNavReady;
    private readonly ICallGateSubscriber<float> _groundProgress;
    private readonly ICallGateSubscriber<float> _flightProgress;
    private readonly ICallGateSubscriber<Vector3, Vector3, int, float, ulong> _planCreate;
    private readonly ICallGateSubscriber<ulong, bool> _planCancel;
    private readonly ICallGateSubscriber<ulong, NavexPlanInfo> _planGetInfo;
    private readonly ICallGateSubscriber<ulong, object> _planRelease;
    private readonly ICallGateSubscriber<ulong, bool> _moveExecute;
    private readonly ICallGateSubscriber<Vector3, int, float, ulong> _moveTo;
    private readonly ICallGateSubscriber<ulong> _currentPlanId;
    private readonly ICallGateSubscriber<object> _moveStop;
    private readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> _queryGroundNearestPoint;

    private ulong _planningPlanId;
    private ulong _readyPlanId;
    private ulong _activePlanId;
    private List<Vector3> _readyWaypoints = [];
    private List<Vector3> _route = [];
    private bool _routeFly;
    private float _routeTolerance;

    public NavexIpc(IDalamudPluginInterface pluginInterface, ILogger<NavexIpc> logger)
    {
        _logger = logger;
        _isNavReady = pluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        _groundProgress = pluginInterface.GetIpcSubscriber<float>("Navex.Nav.GroundProgress");
        _flightProgress = pluginInterface.GetIpcSubscriber<float>("Navex.Nav.FlightProgress");
        _planCreate = pluginInterface.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create");
        _planCancel = pluginInterface.GetIpcSubscriber<ulong, bool>("Navex.Plan.Cancel");
        _planGetInfo = pluginInterface.GetIpcSubscriber<ulong, NavexPlanInfo>("Navex.Plan.GetInfo");
        _planRelease = pluginInterface.GetIpcSubscriber<ulong, object>("Navex.Plan.Release");
        _moveExecute = pluginInterface.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute");
        _moveTo = pluginInterface.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        _currentPlanId = pluginInterface.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
        _moveStop = pluginInterface.GetIpcSubscriber<object>("Navex.Move.Stop");
        _queryGroundNearestPoint =
            pluginInterface.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Ground.NearestPoint");
    }

    public override string InternalName => "Navex";
    public override Version? GetVersion() => IPCSubscriber.Version(InternalName);
    public Version? Version => GetVersion();
    public override bool IsReady() =>
        IpcInvoke.SafeFunc(() => GetVersion() != null && _isNavReady.InvokeFunc(), fallback: false);

    public bool LastPathfindWasPartial { get; private set; }

    public bool IsPathRunning
    {
        get
        {
            UpdateRoute();
            return IpcInvoke.SafeFunc(() => _currentPlanId.InvokeFunc() != 0 || HasRoute, fallback: false);
        }
    }

    public bool IsSimpleMovePathfindInProgress
    {
        get
        {
            ulong planId = CurrentPlanId;
            return planId != 0 && GetPlanInfo(planId).State == Planning;
        }
    }

    private ulong CurrentPlanId => IpcInvoke.SafeFunc(() => _currentPlanId.InvokeFunc(), 0UL);

    private bool HasRoute
    {
        get
        {
            lock (_syncRoot)
                return _route.Count > 0;
        }
    }

    public async Task<List<Vector3>> Pathfind(Vector3 localPlayerPosition, Vector3 targetPosition, bool fly,
        CancellationToken cancellationToken)
    {
        LastPathfindWasPartial = false;
        CancelReadyPlan();
        ulong planId = 0;
        bool readyForExecution = false;
        bool replannedPartialEndpoint = false;
        try
        {
            planId = _planCreate.InvokeFunc(localPlayerPosition, targetPosition, GetNavigationMode(fly), 0.25f);
            if (planId == 0)
                return [];

            lock (_syncRoot)
                _planningPlanId = planId;

            using CancellationTokenRegistration registration = cancellationToken.Register(() => CancelPlan(planId));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NavexPlanInfo info = _planGetInfo.InvokeFunc(planId);
                switch (info.State)
                {
                    case Planning:
                        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                        break;
                    case Ready:
                        List<Vector3> waypoints = info.Waypoints ?? [];
                        if (waypoints.Count == 0)
                            return [];

                        lock (_syncRoot)
                        {
                            _planningPlanId = 0;
                            _readyPlanId = planId;
                            _readyWaypoints = waypoints;
                        }
                        LastPathfindWasPartial = replannedPartialEndpoint;
                        readyForExecution = true;
                        return [localPlayerPosition, .. waypoints];
                    case PlanFailed:
                        List<Vector3> partialWaypoints = info.Waypoints ?? [];
                        if (!replannedPartialEndpoint && partialWaypoints.Count > 0)
                        {
                            Vector3 partialEnd = partialWaypoints[^1];
                            float remainingDistance = Vector3.Distance(partialEnd, targetPosition);
                            if (remainingDistance <= MaxPartialEndpointDistance)
                            {
                                replannedPartialEndpoint = true;
                                _logger.LogInformation(
                                    "Navex returned partial route ({Count} points) ending {Distance:F1}m from target; re-planning to reachable endpoint {Endpoint}",
                                    partialWaypoints.Count, remainingDistance, partialEnd);

                                ReleasePlan(planId);
                                planId = _planCreate.InvokeFunc(localPlayerPosition, partialEnd,
                                    GetNavigationMode(fly), 0.25f);
                                lock (_syncRoot)
                                    _planningPlanId = planId;
                                if (planId == 0)
                                    return [];
                                continue;
                            }
                        }
                        return [];
                    default:
                        throw new InvalidOperationException($"Navex plan {planId} ended in state {info.State}");
                }
            }
        }
        catch (IpcNotReadyError e)
        {
            _logger.LogWarning(e, "Could not pathfind via Navex {Version}", Version);
            throw;
        }
        finally
        {
            lock (_syncRoot)
            {
                if (_planningPlanId == planId)
                    _planningPlanId = 0;
            }

            if (planId != 0 && !readyForExecution)
                ReleasePlan(planId);
        }
    }

    public void MoveTo(List<Vector3> position, bool fly)
    {
        if (TryExecuteReadyPlan(position))
            return;

        _logger.LogInformation("Navex ready plan not executable, falling back to per-waypoint route ({Count} points)",
            position.Count);
        Stop();
        StartRoute(position, fly, 0.25f);
    }

    public Vector3? GetPointOnFloor(Vector3 position, bool unlandable, float range = 0.2f) =>
        IpcInvoke.SafeFunc(() =>
            _queryGroundNearestPoint.InvokeFunc(position, new Vector3(range, 1024f, range)), fallback: null);

    public bool SimplePathfindAndMoveTo(Vector3 destination, bool fly)
    {
        if (!IsReady())
            return false;

        Stop();
        return StartRoute([destination], fly, 0.25f);
    }

    public bool SimplePathfindAndMoveCloseTo(Vector3 destination, bool fly, float range)
    {
        if (!IsReady())
            return false;

        Stop();
        return StartRoute([destination], fly, range);
    }

    public List<Vector3> GetWaypoints()
    {
        UpdateRoute();
        ulong activePlanId;
        List<Vector3> remainingRoute;
        lock (_syncRoot)
        {
            activePlanId = _activePlanId;
            remainingRoute = _route.Count > 0 ? _route.Skip(1).ToList() : [];
        }

        if (activePlanId == 0)
            return remainingRoute;

        NavexPlanInfo info = GetPlanInfo(activePlanId);
        return [.. (info.Waypoints ?? []), .. remainingRoute];
    }

    public int GetBuildProgress() =>
        IpcInvoke.SafeFunc(() =>
        {
            float ground = _groundProgress.InvokeFunc();
            float flight = _flightProgress.InvokeFunc();
            float progress = ground >= 0 ? ground : flight;
            return progress < 0 ? (IsReady() ? 100 : 0) : Math.Clamp((int)(progress * 100), 0, 100);
        }, 0);

    public void Stop()
    {
        if (Version != null)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string caller = string.Join(" <- ", new System.Diagnostics.StackTrace().GetFrames().Skip(1).Take(3)
                    .Select(f => $"{f.GetMethod()?.DeclaringType?.Name}.{f.GetMethod()?.Name}"));
                _logger.LogDebug("Stopping Navex movement (caller: {Caller})", caller);
            }
            IpcInvoke.SafeAction(() => _moveStop.InvokeAction(), _logger,
                "Could not stop navigating via Navex {Version}", Version);
        }

        ulong planningPlanId;
        ulong readyPlanId;
        ulong activePlanId;
        lock (_syncRoot)
        {
            planningPlanId = _planningPlanId;
            readyPlanId = _readyPlanId;
            activePlanId = _activePlanId;
            _planningPlanId = 0;
            _readyPlanId = 0;
            _activePlanId = 0;
            _readyWaypoints = [];
            _route = [];
        }

        if (planningPlanId != 0)
            CancelPlan(planningPlanId);
        foreach (ulong planId in new[] { planningPlanId, readyPlanId, activePlanId }.Where(x => x != 0).Distinct())
            ReleasePlan(planId);
    }

    private bool TryExecuteReadyPlan(List<Vector3> position)
    {
        ulong readyPlanId;
        lock (_syncRoot)
        {
            readyPlanId = _readyPlanId;
            if (readyPlanId == 0 || !_readyWaypoints.SequenceEqual(position))
                return false;

            _readyPlanId = 0;
            _readyWaypoints = [];
        }

        StopActiveMovement();
        bool started = IpcInvoke.SafeFunc(() => _moveExecute.InvokeFunc(readyPlanId), fallback: false, _logger,
            "Could not execute Navex plan {Version}", Version);
        if (started)
        {
            lock (_syncRoot)
                _activePlanId = readyPlanId;
            return true;
        }

        ReleasePlan(readyPlanId);
        return false;
    }

    private bool StartRoute(List<Vector3> position, bool fly, float tolerance)
    {
        if (position.Count == 0)
            return false;

        lock (_syncRoot)
        {
            _route = [.. position];
            _routeFly = fly;
            _routeTolerance = tolerance;
        }
        return StartNextRouteLeg();
    }

    private bool StartNextRouteLeg()
    {
        Vector3 destination;
        bool fly;
        float tolerance;
        lock (_syncRoot)
        {
            if (_route.Count == 0)
                return false;

            destination = _route[0];
            fly = _routeFly;
            tolerance = _routeTolerance;
        }

        ulong planId = IpcInvoke.SafeFunc(
            () => _moveTo.InvokeFunc(destination, GetNavigationMode(fly), tolerance), 0UL, _logger,
            "Could not move via Navex {Version}", Version);
        lock (_syncRoot)
        {
            _activePlanId = planId;
            if (planId == 0)
                _route = [];
        }
        return planId != 0;
    }

    private void UpdateRoute()
    {
        ulong activePlanId;
        lock (_syncRoot)
            activePlanId = _activePlanId;
        if (activePlanId == 0 || CurrentPlanId == activePlanId)
            return;

        NavexPlanInfo info = GetPlanInfo(activePlanId);
        int remainingRoute;
        lock (_syncRoot)
            remainingRoute = _route.Count;
        if (info.State == Arrived)
            _logger.LogDebug(
                "Navex plan {PlanId} ended: state={State}, pathStatus={PathStatus}, step={Step}/{Total}, action={Action}, destination={Destination}, remainingRoute={Remaining}",
                activePlanId, info.State, info.PathStatus, info.CurrentStep, info.TotalSteps, info.CurrentAction,
                info.Destination, remainingRoute);
        else
            _logger.LogInformation(
                "Navex plan {PlanId} ended: state={State}, pathStatus={PathStatus}, step={Step}/{Total}, action={Action}, destination={Destination}, remainingRoute={Remaining}",
                activePlanId, info.State, info.PathStatus, info.CurrentStep, info.TotalSteps, info.CurrentAction,
                info.Destination, remainingRoute);
        bool continueRoute;
        lock (_syncRoot)
        {
            if (_activePlanId == activePlanId)
                _activePlanId = 0;

            continueRoute = info.State == Arrived && _route.Count > 0;
            if (continueRoute)
                _route.RemoveAt(0);
            else if (info.State != Arrived)
                _route = [];
        }
        ReleasePlan(activePlanId);

        if (continueRoute && HasRoute)
            StartNextRouteLeg();
    }

    private void StopActiveMovement()
    {
        if (Version != null)
        {
            IpcInvoke.SafeAction(() => _moveStop.InvokeAction(), _logger,
                "Could not stop navigating via Navex {Version}", Version);
        }

        ulong activePlanId;
        lock (_syncRoot)
        {
            activePlanId = _activePlanId;
            _activePlanId = 0;
            _route = [];
        }
        if (activePlanId != 0)
            ReleasePlan(activePlanId);
    }

    private void CancelReadyPlan()
    {
        ulong readyPlanId;
        lock (_syncRoot)
        {
            readyPlanId = _readyPlanId;
            _readyPlanId = 0;
            _readyWaypoints = [];
        }
        if (readyPlanId != 0)
        {
            CancelPlan(readyPlanId);
            ReleasePlan(readyPlanId);
        }
    }

    private void CancelPlan(ulong planId) =>
        IpcInvoke.SafeAction(() => _planCancel.InvokeAction(planId), _logger,
            "Could not cancel Navex plan {PlanId}", planId);

    private void ReleasePlan(ulong planId) =>
        IpcInvoke.SafeAction(() => _planRelease.InvokeAction(planId), _logger,
            "Could not release Navex plan {PlanId}", planId);

    private NavexPlanInfo GetPlanInfo(ulong planId) =>
        IpcInvoke.SafeFunc(() => _planGetInfo.InvokeFunc(planId), fallback: default);

    private static int GetNavigationMode(bool fly) => fly ? 2 : 1;
    }
}
