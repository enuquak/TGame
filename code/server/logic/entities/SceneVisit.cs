using Grpc.Core;
using TGame.Server.Engine;

namespace TGame.Server.Logic;

public sealed record SceneVisitResult(string SceneId, string EntryId, string Version);

public sealed partial class SceneVisit(LogicThread logic, IdGenerator ids)
{
    private sealed record Transition(string Source, string Target)
    {
        public TaskCompletionSource<SceneVisitResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<string, Transition> requests = new(StringComparer.Ordinal);
    private SceneVisitResult? current;
    private (int X, int Y) position;
    private bool transitioning;
    private bool closed;

    internal event Action? Changed;
    internal string? SceneId => current?.SceneId;

    public string Version
    {
        get
        {
            logic.VerifyAccess();
            return current?.Version ?? string.Empty;
        }
    }

    public int X
    {
        get
        {
            logic.VerifyAccess();
            return position.X;
        }
    }

    public int Y
    {
        get
        {
            logic.VerifyAccess();
            return position.Y;
        }
    }

    public SceneVisitResult Start(string sceneId, string entryId)
    {
        logic.VerifyAccess();
        if (closed)
        {
            throw Conflict("The scene visit is closed.");
        }

        if (current is null)
        {
            current = Issue(sceneId, entryId);
            ResetInputs();
            Changed?.Invoke();
        }
        else if (current.SceneId != sceneId || current.EntryId != entryId)
        {
            throw Conflict("A different scene visit is already active.");
        }

        return current;
    }

    public async Task<SceneVisitResult> TransitionAsync(string expectedVersion, string requestId, string targetKey,
        Func<CancellationToken, Task<(string SceneId, string EntryId)>> prepare, Action commit,
        CancellationToken stop = default, GridCell arrival = default)
    {
        logic.VerifyAccess();
        stop.ThrowIfCancellationRequested();
        if (closed)
        {
            throw Conflict("The scene visit is closed.");
        }

        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(targetKey))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Request ID and target are required."));
        }

        // 先按请求查找，已成功的移交即使跨越后续版本也能重放。
        if (requests.TryGetValue(requestId, out var existing))
        {
            if (existing.Source != expectedVersion || existing.Target != targetKey)
            {
                throw Conflict("The request ID is bound to another transition.");
            }

            return await existing.Completion.Task.WaitAsync(stop);
        }

        if (!IsCurrent(expectedVersion) || transitioning)
        {
            throw Conflict("The source visit is stale or a transition is pending.");
        }

        var request = new Transition(expectedVersion, targetKey);
        requests.Add(requestId, request);
        transitioning = true;
        _ = CompleteAsync();
        return await request.Completion.Task;

        async Task CompleteAsync()
        {
            try
            {
                var destination = await prepare(stop);
                logic.VerifyAccess();
                stop.ThrowIfCancellationRequested();
                if (!IsCurrent(expectedVersion))
                {
                    throw Conflict("The source visit is no longer active.");
                }

                var result = Issue(destination.SceneId, destination.EntryId);
                commit();
                if (closed)
                {
                    throw Conflict("The scene visit closed during commit.");
                }

                current = result;
                ResetInputs();
                position = (arrival.X, arrival.Y);
                Changed?.Invoke();
                request.Completion.SetResult(result);
            }
            catch (OperationCanceledException error)
            {
                requests.Remove(requestId);
                request.Completion.SetCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                requests.Remove(requestId);
                request.Completion.SetException(error);
            }
            finally
            {
                transitioning = false;
            }
        }
    }

    public async Task<bool> ReportPositionAsync(string version, Func<CancellationToken, Task<(int X, int Y)>> read,
        CancellationToken stop = default)
    {
        logic.VerifyAccess();
        if (!IsCurrent(version))
        {
            return false;
        }

        stop.ThrowIfCancellationRequested();
        var reported = await read(stop);
        logic.VerifyAccess();
        if (!IsCurrent(version))
        {
            return false;
        }

        stop.ThrowIfCancellationRequested();
        position = reported;
        Changed?.Invoke();
        return true;
    }

    internal bool End(string sceneId, string version)
    {
        logic.VerifyAccess();
        if (SceneId != sceneId || !IsCurrent(version))
        {
            return false;
        }

        current = null;
        ResetInputs();
        position = default;
        Changed?.Invoke();
        return true;
    }

    public void Close()
    {
        logic.VerifyAccess();
        closed = true;
        current = null;
        ResetInputs();
        position = default;
        requests.Clear();
        Changed?.Invoke();
    }

    private bool IsCurrent(string version) => !closed && current is not null && current.Version == version;

    private SceneVisitResult Issue(string sceneId, string entryId)
    {
        if (string.IsNullOrWhiteSpace(sceneId) || string.IsNullOrWhiteSpace(entryId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Scene and entry IDs are required."));
        }

        return new SceneVisitResult(sceneId, entryId, ids.GenId());
    }

    private static RpcException Conflict(string detail) => new(new Status(StatusCode.FailedPrecondition, detail));
}
