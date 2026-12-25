using System.Globalization;
using AwesomeAssertions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Security;
using Xunit;

namespace RuntimeLens.UnitTests;

public class SensitiveDataMaskerTests
{
    private const string Hidden = "***REDACTED***";

    /// <summary>In Turkish, the lower case form of "I" is not "i". Case-insensitive expressions must not depend on that.</summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("az-Latn-AZ")]
    [InlineData("en-US")]
    public void Secrets_ShouldBeMaskedInEveryCulture(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            var masker = new SensitiveDataMasker(new MaskingOptions { CustomPatterns = { "(?i)ticket-id-[0-9]+" } });

            masker.MaskText("APIKEY=abc123").Should().Be("APIKEY=" + Hidden);
            masker.MaskText("API_KEY: abc123").Should().Be("API_KEY: " + Hidden);
            masker.MaskText("CLIENT_SECRET=abc123").Should().Be("CLIENT_SECRET=" + Hidden);
            masker.MaskText("Authorization: BASIC dXNlcjpwYXNz").Should().Be("Authorization: BASIC " + Hidden);
            masker.MaskText("REDIS://user:pw1@cache:6379").Should().Be("REDIS://user:" + Hidden + "@cache:6379");
            masker.MaskText("See TICKET-ID-42.").Should().Be("See " + Hidden + ".");
            masker.IsSensitiveKey("API_KEY").Should().BeTrue();
            masker.IsSensitiveKey("CREDENTIALS").Should().BeTrue();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("Order 17 for customer 4 was loaded")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736")]
    [InlineData("/api/orders/17?page=2&sort=name")]
    [InlineData("Started at 2026-12-25 10:15:30.123, order number 123456789012")]
    [InlineData("key: value, a = b")]
    public void OrdinaryTexts_ShouldBeReturnedAsTheyAre(string text)
    {
        var masker = new SensitiveDataMasker();

        masker.MaskText(text).Should().BeSameAs(text);
        masker.MaskUrl(text).Should().BeSameAs(text);
    }

    [Theory]
    [InlineData("4111111111111111")]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("4111-1111-1111-1111")]
    [InlineData("4111 - 1111 - 1111 - 1111")]
    public void CardNumbers_ShouldBeMaskedInEveryNotation(string number)
        => new SensitiveDataMasker().MaskText($"Paid with {number}!").Should().Be($"Paid with {Hidden}!");

    [Fact]
    public void LongNumbers_ThatAreNoCardNumbersShouldStayVisible()
        => new SensitiveDataMasker().MaskText("Order 1234567890123 was sent").Should().Be("Order 1234567890123 was sent");

    [Fact]
    public void Replacement_ShouldBeUsedLiterally()
    {
        var masker = new SensitiveDataMasker(new MaskingOptions { Replacement = "$1$$" });

        masker.MaskText("password=abc").Should().Be("password=$1$$");
        masker.MaskText("Bearer abc.def").Should().Be("Bearer $1$$");
        masker.MaskKeyValue("password", "abc").Should().Be("$1$$");
    }

    [Fact]
    public void Expressions_ThatTakeTooLongShouldHideTheWholeText()
    {
        var masker = new SensitiveDataMasker(new MaskingOptions { CustomPatterns = { "^(a+)+$" } });

        masker.MaskText(new string('a', 40) + "!").Should().Be(Hidden);
    }

    [Fact]
    public async Task LongTexts_ShouldBeMaskedBeforeTheyAreShortened()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new RuntimeLensOptions { ServiceName = "test" };
        options.Performance.MaxLogMessageLength = 100;
        await using var engine = new RuntimeLensEngine(Microsoft.Extensions.Options.Options.Create(options));

        // The token begins before the limit and ends behind it.
        const string token = "eyJhbGciOiJIUzI1NiJ9.eyJ1c2VyIjoiYWRtaW4ifQ.signature12345";
        var message = new string('x', 79) + " " + token + new string(' ', 400);
        using (engine.StartScope("GET /login", "HTTP"))
        {
            engine.RecordLog(new LogRecord { Severity = LogSeverity.Error, Category = "Auth", Message = message });
        }
        await engine.FlushAsync(TimeSpan.FromSeconds(10), ct);

        var log = (await engine.Store.QueryLogsAsync(new LogQueryOptions(), ct)).Items.Should().ContainSingle().Subject;
        log.Message.Should().Contain(Hidden).And.NotContain("eyJ");
        log.Message.Length.Should().BeLessThanOrEqualTo(103);

        var span = (await engine.Storage.GetTracesAsync(10, cancellationToken: ct)).Should().ContainSingle().Subject;
        span.Logs.Should().ContainSingle().Which.Should().NotContain("eyJ").And.NotEndWith("......");
    }
}
