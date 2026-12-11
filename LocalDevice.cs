// Согласует доступ к локальному устройству между операциями. Право работы освобождается после
// завершения владельца, в том числе при исключении.

namespace BookForm;

// A group of requests to one loaded configuration owns the device until the last reply is read.
internal static class LocalDevice
{
    private static readonly SemaphoreSlim Queue = new(1, 1);
    internal static readonly SemaphoreSlim Preparation = new(1, 1);
    private static readonly object Gate = new();
    private static TaskCompletionSource changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int active;
    private static long version;
    private static string? current;
    private static FileStream? device;

    internal sealed class Lease(long version) : IDisposable
    {
        internal long Version { get; } = version;
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (Gate)
            {
                if (--active == 0) { device?.Dispose(); device = null; }
                changed.TrySetResult();
                changed = NewSignal();
            }
        }
    }

    private static FileStream OpenDevice()
    {
        Directory.CreateDirectory(ResultStore.DefaultRoot);
        return new FileStream(Path.Combine(ResultStore.DefaultRoot, "local-device.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    // Совместимый запрос может разделить уже загруженную конфигурацию. Переход к другой конфигурации ждёт
    // освобождения устройства.
    internal static async Task<Lease> Enter(string key, int slots, CancellationToken token)
    {
        await Queue.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task wait;
                lock (Gate)
                {
                    if (active == 0)
                    {
                        try { device = OpenDevice(); }
                        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { }
                        if (device != null) { current = key; version++; active++; return new(version); }
                        wait = Task.Delay(100, token);
                    }
                    else if (current == key && active < slots) { active++; return new(version); }
                    else wait = changed.Task;
                }
                await wait.WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally { Queue.Release(); }
    }

    internal static Lease? TryCleanup(string key)
    {
        lock (Gate)
        {
            if (active != 0 || current != key) return null;
            try { device = OpenDevice(); }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { return null; }
            active++; return new(++version);
        }
    }
}
