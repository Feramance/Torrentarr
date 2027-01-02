using System.Net;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Database;

public sealed class SqliteFailureDiagnosticsTests
{
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void RawBusyAndLockedIdentifySqliteWithoutChangingTypedDispatchEvidence(int code)
    {
        var raw = new SqliteException("fixture", code);
        var wrapped = new DbUpdateException("fixture", raw);
        var diagnosis = DatabaseFailureDiagnostics.FromException(wrapped, "Arr", "search");
        diagnosis.Dependency.Should().Be("SQLite");
        diagnosis.Cause.Should().Be("database-busy");
        diagnosis.Operation.Should().Be("search");
        diagnosis.TransportStatus.Should().StartWith(code + "/");
        SearchDispatchFailureBinding.IsClaimFailure(diagnosis).Should().BeFalse();

        var typed = new SqliteWriteBusyException("claim Arr search", raw);
        DatabaseFailureDiagnostics.FromException(typed, "Arr", "search").Should().Be(typed.Diagnosis);
        SearchDispatchFailureBinding.IsClaimFailure(typed.Diagnosis).Should().BeTrue();
    }

    [Fact]
    public void OtherFailuresRetainExistingClassification()
    {
        var database = new SqliteException("fixture constraint", 19);
        DatabaseFailureDiagnostics.FromException(database, "Arr", "search").Should().Be(FailureDiagnostics.FromException(database, "Arr", "search"));
        var http = new HttpRequestException("fixture", null, HttpStatusCode.ServiceUnavailable);
        DatabaseFailureDiagnostics.FromException(http, "Arr", "search").Should().Be(FailureDiagnostics.FromException(http, "Arr", "search"));
    }
}
