using Unilens.Projects;

namespace Unilens.Tests.Projects;

public sealed class UnilensConfigurationTests
{
    private const string Root = "/projects/Game";

    [Fact]
    public void ReadsEverySetting()
    {
        UnilensConfiguration configuration = UnilensConfiguration.Parse(
            """
            {
              // Comments and trailing commas are allowed.
              "$schema": "https://example.com/unilens.schema.json",
              "packages": { "loadAsSource": true },
              "analyzers": { "paths": ["Tools/Analyzers/My.Analyzers.dll"], "unity": false, "codeStyle": false },
              "daemon": { "idleTimeout": "2h" },
              "assets": { "enabled": false },
            }
            """,
            Root);

        Assert.Empty(configuration.Warnings);
        Assert.True(configuration.Packages.LoadAsSource);
        Assert.Equal([Path.GetFullPath("/projects/Game/Tools/Analyzers/My.Analyzers.dll")], configuration.Analyzers.Paths);
        Assert.False(configuration.Analyzers.Unity);
        Assert.False(configuration.Analyzers.CodeStyle);
        Assert.Equal(TimeSpan.FromHours(2), configuration.Daemon.IdleTimeout);
        Assert.False(configuration.Assets.Enabled);
    }

    [Fact]
    public void KeepsDefaultsForAnEmptyObject()
    {
        UnilensConfiguration configuration = UnilensConfiguration.Parse("{}", Root);

        Assert.Empty(configuration.Warnings);
        Assert.False(configuration.Packages.LoadAsSource);
        Assert.True(configuration.Analyzers.Unity);
        Assert.True(configuration.Analyzers.CodeStyle);
        Assert.Empty(configuration.Analyzers.Paths);
        Assert.Equal(TimeSpan.FromMinutes(30), configuration.Daemon.IdleTimeout);
        Assert.True(configuration.Assets.Enabled);
    }

    [Theory]
    [InlineData("45", 45 * 60)]
    [InlineData("\"90s\"", 90)]
    [InlineData("\"45m\"", 45 * 60)]
    [InlineData("\"2h\"", 2 * 3600)]
    [InlineData("\"01:30:00\"", 90 * 60)]
    public void ReadsIdleTimeouts(string value, int seconds)
    {
        UnilensConfiguration configuration = UnilensConfiguration.Parse($$"""{ "daemon": { "idleTimeout": {{value}} } }""", Root);

        Assert.Empty(configuration.Warnings);
        Assert.Equal(TimeSpan.FromSeconds(seconds), configuration.Daemon.IdleTimeout);
    }

    [Fact]
    public void WarnsAboutUnknownAndInvalidSettings()
    {
        UnilensConfiguration configuration = UnilensConfiguration.Parse(
            """{ "packages": { "loadAsSource": "yes", "extra": 1 }, "daemon": { "idleTimeout": "soon" }, "colour": "blue" }""",
            Root);

        Assert.False(configuration.Packages.LoadAsSource);
        Assert.Equal(TimeSpan.FromMinutes(30), configuration.Daemon.IdleTimeout);
        Assert.Equal(4, configuration.Warnings.Length);
        Assert.Contains(configuration.Warnings, w => w.Contains("'packages.loadAsSource' must be true or false", StringComparison.Ordinal));
        Assert.Contains(configuration.Warnings, w => w.Contains("unknown setting 'packages.extra'", StringComparison.Ordinal));
        Assert.Contains(configuration.Warnings, w => w.Contains("'daemon.idleTimeout'", StringComparison.Ordinal));
        Assert.Contains(configuration.Warnings, w => w.Contains("unknown setting 'colour'", StringComparison.Ordinal));
    }

    [Fact]
    public void FallsBackToDefaultsForInvalidJson()
    {
        UnilensConfiguration configuration = UnilensConfiguration.Parse("{ not json", Root);

        Assert.Equal(UnilensConfiguration.Default.Packages, configuration.Packages);
        Assert.Single(configuration.Warnings);
    }

    [Fact]
    public void LoadsTheFileFromTheProjectRoot()
    {
        string root = Directory.CreateTempSubdirectory("unilens-config-").FullName;
        try
        {
            Assert.Same(UnilensConfiguration.Default, UnilensConfiguration.Load(root));

            string path = Path.Combine(root, UnilensConfiguration.FileName);
            File.WriteAllText(path, """{ "assets": { "enabled": false } }""");
            UnilensConfiguration configuration = UnilensConfiguration.Load(root);

            Assert.Equal(path, configuration.SourcePath);
            Assert.False(configuration.Assets.Enabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
