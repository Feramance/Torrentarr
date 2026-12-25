using System.Net;
using FluentAssertions;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ArrSeriesEpisodeFetchTests
{
    [Fact]
    public void ShouldSkipSeries_Http415_ReturnsTrue()
    {
        var ex = new ArrApiException("415", HttpStatusCode.UnsupportedMediaType, "");
        ArrSeriesEpisodeFetch.ShouldSkipSeries(ex).Should().BeTrue();
    }

    [Fact]
    public void ShouldSkipSeries_Transport_Rethrows()
    {
        var ex = new ArrApiException("down", statusCode: null, "timeout");
        var act = () => ArrSeriesEpisodeFetch.ShouldSkipSeries(ex);
        act.Should().Throw<ArrApiException>().Which.Should().BeSameAs(ex);
    }
}
