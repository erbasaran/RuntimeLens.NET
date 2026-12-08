using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Security;
using Xunit;

namespace RuntimeLens.UnitTests;

public class SecurityAndMaskingTests
{
    [Fact]
    public void SensitiveDataMasker_ShouldRedactHeadersTokensJwtConnectionStringsAndSqlLiterals()
    {
        var opts = new MaskingOptions { MaskEmails = true };
        var masker = new SensitiveDataMasker(opts);

        masker.MaskKeyValue("Authorization", "Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abc123def456")
            .Should().Be("***REDACTED***");
        masker.MaskKeyValue("X-Api-Key", "sk_live_987654321").Should().Be("***REDACTED***");
        masker.MaskKeyValue("Cookie", "session=xyz").Should().Be("***REDACTED***");
        masker.MaskKeyValue("order.id", "42").Should().Be("42");

        var maskedConn = masker.MaskConnectionString("Server=db.local;Database=App;User Id=sa;Password=UltraSecret!99;Encrypt=True");
        maskedConn.Should().NotContain("UltraSecret!99");
        maskedConn.Should().Contain("Password=***REDACTED***");

        var maskedRedisUri = masker.MaskConnectionString("rediss://default:MyRedisPass@redis.prod:6380");
        maskedRedisUri.Should().NotContain("MyRedisPass");
        maskedRedisUri.Should().Contain("***REDACTED***");

        var maskedUrl = masker.MaskUrl("https://api.example.com/v1/orders?page=1&api_key=secret123&token=tok999");
        maskedUrl.Should().Contain("page=1");
        maskedUrl.Should().NotContain("secret123");
        maskedUrl.Should().NotContain("tok999");

        var maskedSql = masker.MaskSql("SELECT * FROM Users WHERE Email = 'alice@example.com' AND Hash = 0xDEADBEEF");
        maskedSql.Should().NotContain("alice@example.com");
        maskedSql.Should().NotContain("0xDEADBEEF");
        maskedSql.Should().Contain("'?'");
        maskedSql.Should().Contain("0x?");

        var maskedEmail = masker.MaskText("Contact user john.doe@corp.io for access");
        maskedEmail.Should().NotContain("john.doe@corp.io");
    }

    [Fact]
    public async Task Engine_ShouldMaskSensitiveTagsAndLogsBeforeStoring()
    {
        var ct = TestContext.Current.CancellationToken;
        var opts = new RuntimeLensOptions();
        opts.Pipeline.FlushIntervalMs = 50;

        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(opts));

        using (var scope = engine.StartScope("LoginUser", "Auth"))
        {
            scope.AddTag("password", "MyPlainPassword!");
            scope.AddTag("user.role", "Admin");
            engine.RecordLog(new LogRecord
            {
                Severity = LogSeverity.Warning,
                Category = "AuthService",
                Message = "Failed with Bearer eyJhbGciOiJIUzI1NiJ9.eyJ1c2VyIjoiYWRtaW4ifQ.signature12345",
                Properties = new Dictionary<string, string> { ["api_key"] = "top-secret-key", ["attempt"] = "3" }
            });
        }

        await engine.FlushAsync(TimeSpan.FromSeconds(2), ct);
        await Task.Delay(100, ct);

        var traces = await engine.Storage.GetTracesAsync(10, cancellationToken: ct);
        traces.Should().ContainSingle();
        traces[0].Tags.Should().Contain(t => t.Key == "password" && t.Value == "***REDACTED***");
        traces[0].Tags.Should().Contain(t => t.Key == "user.role" && t.Value == "Admin");

        var logs = await engine.Store.QueryLogsAsync(new LogQueryOptions(), ct);
        logs.Items.Should().ContainSingle();
        logs.Items[0].Message.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");
        logs.Items[0].Properties["api_key"].Should().Be("***REDACTED***");
        logs.Items[0].Properties["attempt"].Should().Be("3");
    }
}
