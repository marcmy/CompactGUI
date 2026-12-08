
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Windows.Win32;
using CompactGUI.Logging.Core;
using System.Diagnostics;

namespace CompactGUI.Core;

public sealed class Uncompactor : ICompressor, IDisposable
{

    private readonly FileOperationRunner runner = new();
    private ConcurrentDictionary<string, int> processedFileCount = new ConcurrentDictionary<string, int>();
    private long totalProcessedBytes;
    private int failedFileCount;

    private readonly ILogger<Uncompactor> _logger;

    public Uncompactor(ILogger<Uncompactor>? logger = null)
    {
        _logger = logger ?? NullLogger<Uncompactor>.Instance;
    }

    public async Task<bool> RunAsync(List<string>? filesList, IProgress<CompressionProgress>? progressMonitor = null, int maxParallelism = 1)
    {
        filesList ??= [];
        var workItems = filesList
            .Where(File.Exists)
            .Select(file => new CompressionWorkItem(file, new FileInfo(file).Length))
            .ToList();
        int totalFiles = workItems.Count;
        long totalBytes = workItems.Sum(file => file.UncompressedSize);
        if (maxParallelism <= 0) maxParallelism = Environment.ProcessorCount;
        totalProcessedBytes = 0;
        failedFileCount = 0;
        processedFileCount.Clear();
        progressMonitor?.Report(CompressionProgress.CreateWorkList(workItems, totalBytes));

        if (totalFiles == 0)
        {
            progressMonitor?.Report(new CompressionProgress(100, string.Empty));
            return true;
        }

        maxParallelism = Math.Min(maxParallelism, totalFiles);
        if (maxParallelism > 1)
        {
            long largestFileSize = workItems.Max(file => file.UncompressedSize);
            var roots = workItems.Select(file => Path.GetPathRoot(Path.GetFullPath(file.FileName))!)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            if (roots.Any(root => !FileOperationRecovery.HasRoomForParallelWork(root, maxParallelism, largestFileSize)))
                maxParallelism = 1;
        }

        UncompactorLog.StartingDecompression(_logger, totalFiles, maxParallelism);
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            await runner.RunAsync(
                workItems,
                maxParallelism,
                file => file.UncompressedSize,
                file => ProcessFile(file, totalFiles, totalBytes, progressMonitor),
                (file, result) => CompleteFile(file, result, totalFiles, totalBytes, progressMonitor),
                retryWhileProgress: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) {
            UncompactorLog.DecompressionCanceled(_logger);
            return false; 
        }
        finally { sw.Stop(); }

        UncompactorLog.DecompressionCompleted(_logger, Math.Round(sw.Elapsed.TotalSeconds, 3));
        return true;

    }

    private FileOperationResult ProcessFile(
        CompressionWorkItem file,
        int totalFiles,
        long totalBytes,
        IProgress<CompressionProgress>? progressMonitor)
    {
        UncompactorLog.ProcessingFile(_logger, file.FileName);
        long currentProcessedBytes = Interlocked.Read(ref totalProcessedBytes);
        progressMonitor?.Report(CompressionProgress.CreateFileUpdate(
            CalculateProgressPercent(currentProcessedBytes, totalBytes),
            file,
            CompressionFileState.Processing,
            currentProcessedBytes,
            processedFileCount.Count,
            totalFiles,
            Volatile.Read(ref failedFileCount),
            totalBytes));

        return WOFDecompressFile(file.FileName);
    }

    private void CompleteFile(
        CompressionWorkItem file,
        FileOperationResult operation,
        int totalFiles,
        long totalBytes,
        IProgress<CompressionProgress>? progressMonitor)
    {
        bool succeeded = operation.Succeeded;
        long? sizeOnDisk = null;
        if (succeeded)
        {
            long currentSizeOnDisk = SharedMethods.GetFileSizeOnDisk(file.FileName);
            if (currentSizeOnDisk >= 0) sizeOnDisk = currentSizeOnDisk;
        }
        else
        {
            UncompactorLog.FileDecompressionFailed(_logger, file.FileName, operation.FailureReason!);
            Interlocked.Increment(ref failedFileCount);
        }

        processedFileCount.TryAdd(file.FileName, 1);
        long currentProcessedBytes = Interlocked.Add(ref totalProcessedBytes, file.UncompressedSize);
        progressMonitor?.Report(CompressionProgress.CreateFileUpdate(
            CalculateProgressPercent(currentProcessedBytes, totalBytes),
            file,
            succeeded ? CompressionFileState.Completed : CompressionFileState.Failed,
            currentProcessedBytes,
            processedFileCount.Count,
            totalFiles,
            Volatile.Read(ref failedFileCount),
            totalBytes,
            sizeOnDisk,
            operation.FailureReason));

    }

    private static int CalculateProgressPercent(long processedBytes, long totalBytes)
    {
        return totalBytes <= 0
            ? 100
            : Math.Clamp((int)((double)processedBytes / totalBytes * 100.0), 0, 100);
    }

    private unsafe FileOperationResult WOFDecompressFile(string file)
    {
        try
        {
            using (SafeFileHandle fs = File.OpenHandle(file))
            {
                uint bytesReturned;
                bool succeeded = PInvoke.DeviceIoControl(
                    (Windows.Win32.Foundation.HANDLE)fs.DangerousGetHandle(),
                    WOFHelper.FSCTL_DELETE_EXTERNAL_BACKING,
                    null,
                    0,
                    null,
                    0,
                    &bytesReturned,
                    null);

                GC.KeepAlive(fs);

                if (succeeded) return new FileOperationResult(true);

                int errorCode = Marshal.GetLastPInvokeError();
                string failureReason = errorCode == 0
                    ? "Windows rejected the decompression request."
                    : new Win32Exception(errorCode).Message;
                return new FileOperationResult(false, failureReason, FileOperationRecovery.IsInsufficientDiskSpaceError(errorCode));
            }  
        }
        catch (Exception ex) { 
            return new FileOperationResult(false, ex.Message, FileOperationRecovery.IsInsufficientDiskSpaceHResult(ex.HResult));
        }
    }

    public void Pause()
    {
        UncompactorLog.DecompressionPaused(_logger);
        runner.Pause();
    }


    public void Resume()
    {
        runner.Resume();
        UncompactorLog.DecompressionResumed(_logger);
    }


    public void Cancel()
    {
        runner.Cancel();
    }


    public void Dispose()
    {
        runner.Dispose();
    }







}
