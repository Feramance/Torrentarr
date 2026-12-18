using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class MaintenanceHistoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadableRecordsSurviveATornAppend(bool rotate)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "history.jsonl");
            var first = new MaintenanceRunSummary();
            var recent = new MaintenanceRunSummary();
            File.WriteAllText(path, JsonConvert.SerializeObject(first) + Environment.NewLine + "{\"Run");
            MaintenanceCoordinator.WriteHistory(path, recent, rotate ? 1 : long.MaxValue);

            var recovered = MaintenanceCoordinator.ReadHistory(path, NullLogger.Instance);
            Assert.Equal(new[] { first.RunId, recent.RunId }, recovered.Select(run => run.RunId));
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }
}
