using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AwesomeAssertions;
using CentralCollector;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace RuntimeLens.IntegrationTests;

/// <summary>The collector is the part that other machines can reach, so it must not start with settings everybody knows.</summary>
public sealed class CollectorSetupTests
{
    private const string Password = "a-password-of-my-own";
    private const string Key = "a-random-ingest-key";

    [Theory]
    [InlineData(true, Password, null, Key, 0)]
    [InlineData(true, Password, "0123456789abcdef0123456789abcdef", Key, 0)]
    [InlineData(false, "", null, Key, 0)]
    [InlineData(true, "", null, Key, 1)]
    [InlineData(true, "password", null, Key, 1)]
    [InlineData(true, " ChangeMe!RuntimeLens2026 ", null, Key, 1)]
    [InlineData(true, Password, "too-short", Key, 1)]
    [InlineData(true, Password, "replace-with-a-random-32-plus-character-secret-key", Key, 1)]
    [InlineData(false, "", null, "", 1)]
    [InlineData(true, "", "too-short", "ChangeMe-Ingest-Key-2026", 3)]
    public void Secrets_ShouldBeSetBeforeTheCollectorStarts(bool authEnabled, string password, string? signingKey, string ingestKey, int problems)
        => CollectorSecurity.FindProblems(authEnabled, password, signingKey, ingestKey).Should().HaveCount(problems);

    [Fact]
    public void ForwardedHeaders_ShouldOnlyBeAcceptedFromKnownProxies()
    {
        var options = new ForwardedHeadersOptions();
        CollectorSecurity.TrustProxies(options, "10.0.0.5, 172.16.0.0/12");
        options.KnownProxies.Should().Contain(IPAddress.Parse("10.0.0.5"));
        options.KnownIPNetworks.Should().Contain(n => n.Contains(IPAddress.Parse("172.20.0.3")));

        var act = () => CollectorSecurity.TrustProxies(new ForwardedHeadersOptions(), "proxy.internal");
        act.Should().Throw<InvalidOperationException>().WithMessage("*proxy.internal*");
    }

    [Fact]
    public void Container_ShouldUseTheRuntimeOfTheTargetFramework()
    {
        var root = FindRepository();
        var framework = XDocument.Load(Path.Combine(root, "samples", "CentralCollector", "CentralCollector.csproj")).Descendants("TargetFramework").Single().Value;
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile"));

        Regex.Match(dockerfile, @"^ARG DOTNET_VERSION=(\S+)", RegexOptions.Multiline).Groups[1].Value.Should().Be(framework["net".Length..]);
        var images = Regex.Matches(dockerfile, @"^FROM mcr\.microsoft\.com/dotnet/(\w+):(\S+)", RegexOptions.Multiline);
        images.Select(m => m.Groups[1].Value).Should().Equal("sdk", "aspnet");
        images.Should().OnlyContain(m => m.Groups[2].Value == "${DOTNET_VERSION}", "the application runs on the version it was built for");
    }

    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "RuntimeLens.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository was not found.");
    }
}
