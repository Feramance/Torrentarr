using FluentAssertions;
using Xunit;

namespace Torrentarr.Host.Tests;

public class PreCommitAutofixWorkflowTests
{
    [Fact]
    public void Workflow_IsCalledByRequiredCi()
    {
        GetWorkflowText().Should().Contain("workflow_call:");
        var build = GetRepositoryFileText(Path.Combine(".github", "workflows", "build.yml"));
        build.Should().Contain("uses: ./.github/workflows/pre-commit.yml");
        build.Should().Contain("name: CI gate");
    }

    [Fact]
    public void Workflow_FormatsAndUploadsPatchOnFailure()
    {
        var workflow = GetWorkflowText();
        workflow.Should().Contain("pre-commit run --all-files");
        workflow.Should().Contain("if: failure()");
        workflow.Should().Contain("git diff --binary --full-index --no-ext-diff > pre-commit.patch");
    }

    [Fact]
    public void Autofixes_ArePublishedForReviewWithoutWritePermissions()
    {
        var workflow = GetWorkflowText();

        workflow.Should().Contain("permissions:\n  contents: read");
        workflow.Should().Contain("persist-credentials: false");
        workflow.Should().Contain("uses: actions/upload-artifact@");
        workflow.Should().NotContain("contents: write");
        workflow.Should().NotContain("git push");
        workflow.Should().NotContain("commit-autofixes:");
    }

    [Fact]
    public void FormatterHooks_UseVersionedPinsRatherThanFloatingRefs()
    {
        var config = GetRepositoryFileText(".pre-commit-config.yaml");

        // The autoupdate workflow intentionally changes these version tags.
        config.Should().MatchRegex(@"(?m)^- repo: https://github\.com/macisamuele/language-formatters-pre-commit-hooks\n  rev: v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$");
        config.Should().MatchRegex(@"(?m)^- repo: https://github\.com/pre-commit/mirrors-prettier\n  rev: v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$");
    }

    private static string GetWorkflowText()
        => GetRepositoryFileText(Path.Combine(".github", "workflows", "pre-commit.yml"));

    private static string GetRepositoryFileText(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate).ReplaceLineEndings("\n");

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate {relativePath}.");
    }
}
