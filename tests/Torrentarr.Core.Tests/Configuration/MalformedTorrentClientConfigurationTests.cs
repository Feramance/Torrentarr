using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

[Collection("Configuration environment")]
public sealed class MalformedTorrentClientConfigurationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "malformed-client-config-" + Guid.NewGuid());

    [Theory]
    [InlineData("TorrentClient = 'fixture-invalid-value'")]
    [InlineData("TorrentClient = ['fixture-invalid-value']")]
    [InlineData("[TorrentClient]\nqBit = 'fixture-invalid-value'")]
    [InlineData("[TorrentClient]\nqBit = ['fixture-invalid-value']\n[TorrentClient.other]\nDisabled = true")]
    public void MalformedCanonicalClientTablesAreNeverLoadedOrOverwritten(string malformed)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "config.toml");
        File.WriteAllText(path, $"{malformed}\n[Settings]\nConfigVersion = '{ConfigurationLoader.ExpectedConfigVersion}'\n");
        var before = File.ReadAllBytes(path);
        var loader = new ConfigurationLoader(path);
        foreach (var persist in new[] { false, true })
        {
            FluentActions.Invoking(() => loader.Load(persistMigrations: persist)).Should()
                .Throw<InvalidDataException>().WithMessage("*torrent client*table*");
            File.ReadAllBytes(path).Should().Equal(before);
            File.Exists(path + ".bak").Should().BeFalse();
        }

        // Even a previously valid in-memory configuration cannot overwrite an invalid on-disk map.
        FluentActions.Invoking(() => loader.SaveConfig(new TorrentarrConfig())).Should()
            .Throw<InvalidDataException>().WithMessage("*torrent client*table*");
        FluentActions.Invoking(() => loader.SerializeConfig(new TorrentarrConfig())).Should()
            .Throw<InvalidDataException>().WithMessage("*torrent client*table*");
        FluentActions.Invoking(() => loader.PersistGeneratedApiToken("fixture-token")).Should()
            .Throw<InvalidDataException>().WithMessage("*torrent client*table*");
        File.ReadAllBytes(path).Should().Equal(before);
        File.Exists(path + ".bak").Should().BeFalse();
    }

    [Fact]
    public void CanonicalEmptyAndLiteralClientTablesRemainValid()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "config.toml");
        var loader = new ConfigurationLoader(path);
        File.WriteAllText(path, $"[Settings]\nConfigVersion = '{ConfigurationLoader.ExpectedConfigVersion}'\n[TorrentClient]\n");
        loader.Load(persistMigrations: false).TorrentClients.Should().BeEmpty();

        File.AppendAllText(path, "[TorrentClient.\"seed.box\"]\nDisabled = true\n");
        var config = loader.Load(persistMigrations: false);
        config.TorrentClients.Should().ContainKey("seed.box");
        config.TorrentClients["seed.box"].Disabled.Should().BeTrue();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
