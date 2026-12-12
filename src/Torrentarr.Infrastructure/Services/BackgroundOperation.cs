using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

public sealed record BackgroundOperationStatus<T>(Guid Id, string State, T? Result = default, string? Error = null)
{
    internal bool IsActive => State is "queued" or "running";
}

public sealed class BackgroundOperation<T>(ILogger<BackgroundOperation<T>> logger) : BackgroundService
{
    private readonly object _gate = new();
    private readonly Channel<Func<CancellationToken, Task<T>>> _work = Channel.CreateBounded<Func<CancellationToken, Task<T>>>(1);
    private BackgroundOperationStatus<T>? _status;
    private string? _key;

    public BackgroundOperationStatus<T>? Status
    {
        get { lock (_gate) return _status; }
    }

    public BackgroundOperationStatus<T>? Submit(string key, Func<CancellationToken, Task<T>> work)
    {
        lock (_gate)
        {
            if (_status is { IsActive: true })
                return _key == key ? _status : null;
            var status = new BackgroundOperationStatus<T>(Guid.NewGuid(), "queued");
            if (!_work.Writer.TryWrite(work)) return null;
            _status = status;
            _key = key;
            return status;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var work in _work.Reader.ReadAllAsync(stoppingToken))
        {
            BackgroundOperationStatus<T> status;
            lock (_gate) { status = _status! with { State = "running" }; _status = status; }
            try { status = status with { State = "completed", Result = await work(stoppingToken) }; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (BackgroundOperationException ex) { status = status with { State = "failed", Error = ex.Message }; }
            catch (Exception ex)
            {
                logger.LogWarning("Background operation {Operation} failed ({ErrorType})", typeof(T).Name, ex.GetType().Name);
                status = status with { State = "failed", Error = "The operation failed. Refresh its status and retry." };
            }
            lock (_gate) _status = status;
        }
    }
}

public sealed class BackgroundOperationException(string message) : InvalidOperationException(message);
