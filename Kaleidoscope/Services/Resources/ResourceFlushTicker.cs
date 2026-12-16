using Dalamud.Plugin.Services;
using OtterGui.Services;

namespace Kaleidoscope.Services.Resources;

/// <summary>
/// Drives ResourceDbWriter.FlushOnce() from the framework tick at ~1 s cadence.
/// Flush itself runs off-thread via Task.Run so the framework tick stays cheap; only one flush runs at a time.
/// On dispose, flushes until the queue is empty (up to 10 s) so pending writes aren't lost on unload.
/// </summary>
public sealed class ResourceFlushTicker : IDisposable, IRequiredService
{
    private static readonly TimeSpan FinalFlushTimeout = TimeSpan.FromSeconds(10);

    private readonly IFramework _framework;
    private readonly ResourceDbWriter _writer;
    private readonly IPluginLog _log;
    private DateTime _nextFlush;
    private const int FlushIntervalMs = 1000;
    private int _consecutiveFailures;
    private int _flushRunning;
    private long _reportedDropped;

    public ResourceFlushTicker(IFramework framework, ResourceDbWriter writer, IPluginLog log)
    {
        _framework = framework;
        _writer = writer;
        _log = log;
        _framework.Update += OnTick;
    }

    private void OnTick(IFramework f)
    {
        var now = DateTime.UtcNow;
        if (now < _nextFlush) return;
        var interval = _consecutiveFailures >= 3 ? 10_000 : FlushIntervalMs;
        _nextFlush = now.AddMilliseconds(interval);

        if (_writer.PendingCount == 0) return;
        if (Interlocked.CompareExchange(ref _flushRunning, 1, 0) != 0) return;

        Task.Run(() =>
        {
            try
            {
                _writer.FlushOnce();
                _consecutiveFailures = 0;
            }
            catch (Exception ex)
            {
                _consecutiveFailures++;
                _log.Warning($"[ResourceFlushTicker] Flush failed (#{_consecutiveFailures}), {_writer.PendingCount} write(s) kept for retry: {ex.Message}");
            }
            finally
            {
                ReportDropped();
                Volatile.Write(ref _flushRunning, 0);
            }
        });
    }

    private void ReportDropped()
    {
        var dropped = _writer.DroppedCount;
        if (dropped == _reportedDropped) return;
        _log.Error($"[ResourceFlushTicker] {dropped - _reportedDropped} write(s) could not be stored ({dropped} total this session)");
        _reportedDropped = dropped;
    }

    public void Dispose()
    {
        _framework.Update -= OnTick;
        try
        {
            var remaining = _writer.FlushAll(FinalFlushTimeout);
            if (remaining > 0)
                _log.Error($"[ResourceFlushTicker] {remaining} write(s) still pending after {FinalFlushTimeout.TotalSeconds:N0} s on unload");
        }
        catch (Exception ex)
        {
            _log.Error($"[ResourceFlushTicker] Final flush failed: {ex.Message}");
        }
        ReportDropped();
    }
}
