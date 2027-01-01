namespace Questionable.External;

[RegisterSingleton]
internal sealed class NavmeshIpc : Ipc
{
    private readonly Configuration _configuration;
    private readonly VNavmeshIpc _vnavmesh;
    private readonly NavexIpc _navex;

    public NavmeshIpc(Configuration configuration, VNavmeshIpc vnavmesh, NavexIpc navex)
    {
        _configuration = configuration;
        _vnavmesh = vnavmesh;
        _navex = navex;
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
        Current.GetPointOnFloor(new Vector3(level.X, level.Y, level.Z), unlandable: false);

    public Vector3? GetPointOnFloor(Vector3 position, bool unlandable, float range = 0.2f) =>
        Current.GetPointOnFloor(position, unlandable, range);

    public bool SimplePathfindAndMoveTo(Vector3 destination, bool fly) =>
        Current.SimplePathfindAndMoveTo(destination, fly);

    public bool SimplePathfindAndMoveCloseTo(Vector3 destination, bool fly, float range) =>
        Current.SimplePathfindAndMoveCloseTo(destination, fly, range);

    public List<Vector3> GetWaypoints() => Current.GetWaypoints();
    public int GetBuildProgress() => Current.GetBuildProgress();
}
