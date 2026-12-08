using System.Collections.Concurrent;

namespace CompactGUI.Core;

internal sealed class FileOperationRunner : IDisposable
{
    private readonly ManualResetEventSlim pauseGate = new(initialState: true);
    private readonly CancellationTokenSource cancellation = new();
    private readonly object startGate = new();

    public CancellationToken Token => cancellation.Token;

    public async Task RunAsync<T>(
        IReadOnlyList<T> files,
        int maxParallelism,
        Func<T, long> getFileSize,
        Func<T, FileOperationResult> processFile,
        Action<T, FileOperationResult> completeFile,
        bool retryWhileProgress)
    {
        ConcurrentBag<T> deferred = new();
        ParallelOptions options = new()
        {
            MaxDegreeOfParallelism = maxParallelism,
            CancellationToken = Token
        };

        await Parallel.ForEachAsync(files, options, (file, token) =>
        {
            FileOperationResult result = ProcessFile(file, processFile, token);
            if (result.InsufficientDiskSpace)
                deferred.Add(file);
            else
                completeFile(file, result);

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        List<T> pending = deferred.OrderBy(getFileSize).ToList();
        while (pending.Count > 0)
        {
            bool madeProgress = false;
            List<(T File, FileOperationResult Result)> remaining = [];

            foreach (T file in pending)
            {
                FileOperationResult result = ProcessFile(file, processFile, Token);
                if (retryWhileProgress && result.InsufficientDiskSpace)
                    remaining.Add((file, result));
                else
                    completeFile(file, result);

                madeProgress |= result.Succeeded;
            }

            Token.ThrowIfCancellationRequested();
            if (!madeProgress)
            {
                foreach (var (file, result) in remaining)
                    completeFile(file, result);

                break;
            }

            pending = remaining.Select(entry => entry.File).ToList();
        }

        Token.ThrowIfCancellationRequested();
    }

    private FileOperationResult ProcessFile<T>(
        T file, Func<T, FileOperationResult> processFile, CancellationToken token)
    {
        pauseGate.Wait(token);
        lock (startGate)
        {
            // A file admitted here can finish and report its outcome after cancellation.
            Token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
        }

        return processFile(file);
    }

    public void Pause() => pauseGate.Reset();

    public void Resume() => pauseGate.Set();

    public void Cancel()
    {
        lock (startGate)
        {
            cancellation.Cancel();
        }
    }

    public void Dispose()
    {
        pauseGate.Dispose();
        cancellation.Dispose();
    }
}
