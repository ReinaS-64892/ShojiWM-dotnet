namespace ShojiWM;

public interface IPoll
{
    double NowMs { get; }
    bool Cancelled { get; }
    void Cancel();
}

public interface IScheduler
{
    /// Runs once per due compositor tick. Set invalidateRuntime to false when
    /// the callback only issues actions or updates tracked signals.
    IPoll CreatePoll(double intervalMs, Action<IPoll> callback, bool invalidateRuntime = true);
}
