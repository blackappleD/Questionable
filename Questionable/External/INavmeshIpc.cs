// Authored with LLM assistance, changes must be reviewed and owned by a human.
// Initial version reviewed and owned by @QianChangUwU

namespace Questionable.External;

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
