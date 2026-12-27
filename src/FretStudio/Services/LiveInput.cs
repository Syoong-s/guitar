namespace FretStudio.Services;

/// <summary>The audio callback publishes positions, never window objects.
/// A UI timer reads the newest result, avoiding a queue of audio callbacks.</summary>
internal sealed class LiveInput(ScoreFollower follower) : IDisposable
{
    readonly Microphone input = new();
    readonly Lock gate = new();
    bool disposed;

    public LivePosition Position
    {
        get
        {
            lock (gate)
                return follower.Position;
        }
    }

    public void Start(string device, Action<Exception> failed) => input.StartStream(Push, failed, device);

    public void Push(ReadOnlySpan<float> data)
    {
        lock (gate)
            if (!disposed)
                follower.Push(data);
    }

    public SessionReview? Review()
    {
        lock (gate)
            return follower.Review();
    }

    public void Locate(int step)
    {
        lock (gate)
            follower.Locate(step);
    }

    public void Dispose()
    {
        lock (gate)
            disposed = true;
        input.Dispose();
    }
}
