using RuntimeLens.Utils;
using Xunit;

namespace RuntimeLens.UnitTests;

public class NoiseFilterTests
{
    [Theory]
    [InlineData("GET /.well-known/appspecific/com.chrome.devtools.json")]
    [InlineData("/favicon.ico")]
    [InlineData("/favicon.co")]
    [InlineData("/apple-touch-icon.png")]
    [InlineData("/getScriptTag")]
    [InlineData("/browserLink")]
    [InlineData("/vs/browserLink")]
    [InlineData("/aspnetcore-browser-refresh")]
    [InlineData("site.js.map")]
    [InlineData("styles.css.map")]
    public void IsNoisePath_ShouldDetectBrowserNoiseRequests(string path)
    {
        var isNoise = NoiseFilter.IsNoisePath(path);
        Assert.True(isNoise);
    }

    [Theory]
    [InlineData("GET /api/users")]
    [InlineData("POST /api/orders/allocate")]
    [InlineData("GET /home/index")]
    public void IsNoisePath_ShouldAllowNormalApplicationRequests(string path)
    {
        var isNoise = NoiseFilter.IsNoisePath(path);
        Assert.False(isNoise);
    }
}
