namespace OpenNetLimit.Service;

internal static class EngineLifetime
{
    // The service, command-line host and portable child share one ETW session, pipe and database.
    internal static bool Acquire(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    internal static bool TakePortableFlag(ref string[] args)
    {
        const string flag = "--portable";
        if (!args.Contains(flag, StringComparer.OrdinalIgnoreCase)) return false;
        args = Array.FindAll(args, value => !value.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    // UI owns the only writer. EOF also handles a crash or forced exit without relying on a PID.
    // The anonymous pipe has a synchronous handle: never block the host's startup thread.
    internal static Task WatchOwnerAsync(Stream input, Action stop) => Task.Run(() =>
    {
        try { input.ReadByte(); }
        catch (IOException) { /* A broken pipe also means the owner is gone. */ }
        stop();
    });
}
