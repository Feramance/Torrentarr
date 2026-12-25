using Torrentarr.Infrastructure.Logging;

namespace Torrentarr.Host.Sinks;

public sealed class WorkerLogEventSink(string logsPath, bool waitForConfiguration = false)
    : ServiceLogSink(logsPath, "Host", waitForConfiguration);
