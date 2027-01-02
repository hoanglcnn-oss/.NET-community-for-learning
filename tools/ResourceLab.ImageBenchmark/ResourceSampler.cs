using System.Collections.Concurrent;
using System.Diagnostics;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.Image;
using CrmCommunity.Web.Services.ResourceManagement.Storage;

namespace ResourceLab.ImageBenchmark;

public sealed class ProcessResourceSampler : IDisposable
{
    private readonly Process _process;
    private readonly int _intervalMs;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _samplerThread;
    private long _peakWorkingSetBytes;
    private int _sampleCount;

    public long BaselineWorkingSetBytes { get; }

    public ProcessResourceSampler(int intervalMs)
    {
        _intervalMs = Math.Max(1, intervalMs);
        _process = Process.GetCurrentProcess();
        _process.Refresh();
        BaselineWorkingSetBytes = _process.WorkingSet64;
        _peakWorkingSetBytes = BaselineWorkingSetBytes;

        _samplerThread = new Thread(SampleLoop)
        {
            IsBackground = true,
            Name = "WorkingSetSampler"
        };
        _samplerThread.Start();
    }

    private void SampleLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            SampleOnce();
            Thread.Sleep(_intervalMs);
        }
    }

    private void SampleOnce()
    {
        try
        {
            _process.Refresh();
            var ws = _process.WorkingSet64;
            Interlocked.Increment(ref _sampleCount);

            long currentPeak;
            do
            {
                currentPeak = Interlocked.Read(ref _peakWorkingSetBytes);
                if (ws <= currentPeak)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref _peakWorkingSetBytes, ws, currentPeak) != currentPeak);
        }
        catch
        {
            // Ignore transient refresh errors during sampling.
        }
    }

    public (long PeakWorkingSetBytes, int SampleCount) StopAndRead()
    {
        SampleOnce();
        _cts.Cancel();
        _samplerThread.Join(millisecondsTimeout: 1000);
        return (Interlocked.Read(ref _peakWorkingSetBytes), Volatile.Read(ref _sampleCount));
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

public sealed class CountingImageProcessor(IImageProcessor inner) : IImageProcessor
{
    private int _invocationCount;
    public int InvocationCount => Volatile.Read(ref _invocationCount);

    public Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _invocationCount);
        return inner.ProcessAsync(sourceFilePath, outputDirectory, cancellationToken);
    }

    public Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        ImageProcessingStrategy strategy,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _invocationCount);
        return inner.ProcessAsync(sourceFilePath, outputDirectory, strategy, cancellationToken);
    }
}

public sealed class CountingObjectStorageAdapter(IObjectStorageAdapter inner) : IObjectStorageAdapter
{
    private int _putCount;
    private int _headCount;
    private int _deleteCount;
    private int _openReadCount;
    private readonly ConcurrentQueue<string> _putKeys = new();

    public int PutCount => Volatile.Read(ref _putCount);
    public int HeadCount => Volatile.Read(ref _headCount);
    public int DeleteCount => Volatile.Read(ref _deleteCount);
    public int OpenReadCount => Volatile.Read(ref _openReadCount);
    public IReadOnlyCollection<string> PutKeys => _putKeys.ToArray();

    public async Task<ObjectPutResult> PutObjectAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _putCount);
        _putKeys.Enqueue(key);
        return await inner.PutObjectAsync(key, content, contentType, ct);
    }

    public async Task<ObjectHeadResult?> HeadObjectAsync(string key, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _headCount);
        return await inner.HeadObjectAsync(key, ct);
    }

    public async Task<ObjectReadResult?> OpenReadAsync(string key, ObjectByteRange? range = null, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _openReadCount);
        return await inner.OpenReadAsync(key, range, ct);
    }

    public string GetPresignedReadUrl(string key, TimeSpan? expiry = null)
        => inner.GetPresignedReadUrl(key, expiry);

    public async Task<ObjectDeleteResult> DeleteObjectAsync(string key, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _deleteCount);
        return await inner.DeleteObjectAsync(key, ct);
    }

    public Task<IReadOnlyList<string>> ListKeysAsync(string? subPrefix = null, int maxKeys = 100, CancellationToken ct = default)
        => inner.ListKeysAsync(subPrefix, maxKeys, ct);

    public Task<StorageObjectPage> ListObjectsPageAsync(string? subPrefix = null, int pageSize = 1000, string? continuationToken = null, CancellationToken ct = default)
        => inner.ListObjectsPageAsync(subPrefix, pageSize, continuationToken, ct);

    public Task<StorageObjectListResult> ListAllObjectsAsync(string? subPrefix = null, int pageSize = 1000, int maxObjects = 10_000, CancellationToken ct = default)
        => inner.ListAllObjectsAsync(subPrefix, pageSize, maxObjects, ct);
}
