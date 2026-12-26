using System.Text.Json;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

/// <summary>Buffers the events host-side code records and sends them to the run grain in batches.</summary>
public sealed class GrainEventSink : IRunEventSink, IAsyncDisposable
{
    private readonly IRunGrain _run;
    private readonly ILogger _logger;
    private readonly List<string> _buffer = [];
    private readonly SemaphoreSlim _flush = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public GrainEventSink(IRunGrain run, ILogger logger)
    {
        _run = run;
        _logger = logger;
        _loop = Task.Run(LoopAsync);
    }

    public void Append(RunEvent e)
    {
        lock (_buffer)
            _buffer.Add(JsonSerializer.Serialize(e, EventJson.Options));
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(500), _stop.Token); }
            catch (OperationCanceledException) { break; }
            await FlushAsync();
        }
    }

    public async Task FlushAsync()
    {
        await _flush.WaitAsync();
        try
        {
            string[] batch;
            lock (_buffer)
            {
                if (_buffer.Count == 0)
                    return;
                batch = _buffer.ToArray();
            }
            try
            {
                await _run.AppendEvents(batch);
                lock (_buffer)
                    _buffer.RemoveRange(0, batch.Length);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("could not send {Count} events yet: {Error}", batch.Length, ex.Message);
            }
        }
        finally
        {
            _flush.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        await FlushAsync();
        _stop.Dispose();
    }
}
