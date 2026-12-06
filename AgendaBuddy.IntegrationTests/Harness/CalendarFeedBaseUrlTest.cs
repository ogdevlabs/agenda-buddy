using AgendaBuddy.Calendar.Api.Modules;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// Which origin a calendar-feed link may be built on. The link is a bearer credential, so outside a local run it is
/// built only on a configured https base and never on the caller-written <c>Host</c> header.
/// </summary>
public class CalendarFeedBaseUrlTest
{
    private static string? Resolve(string? configuredBase, bool local, string environment = "Production")
    {
        var values = new Dictionary<string, string?>();
        if (configuredBase is not null) values[CalendarFeedModule.BaseUrlKey] = configuredBase;
        if (local) values["Security:Local"] = "true";

        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("attacker.example");

        return CalendarFeedModule.FeedBaseUrl(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            new StubEnvironment(environment),
            context.Request);
    }

    [Theory]
    [InlineData("https://gateway.example", "https://gateway.example")]
    [InlineData("https://gateway.example/", "https://gateway.example")]
    public void ADeploymentUsesItsConfiguredHttpsBase(string configured, string expected) =>
        Assert.Equal(expected, Resolve(configured, local: false));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://gateway.example")]
    [InlineData("ftp://gateway.example")]
    [InlineData("gateway.example")]
    public void ADeploymentWithoutAnHttpsBaseFailsClosed(string? configured) =>
        Assert.Null(Resolve(configured, local: false));

    [Fact]
    public void ALocalRunMayUseHttpAndTheRequestOrigin()
    {
        Assert.Equal("http://localhost:6080", Resolve("http://localhost:6080", local: true));
        Assert.Equal("http://attacker.example", Resolve(null, local: true));
        Assert.Equal("http://attacker.example", Resolve(null, local: false, environment: "Development"));
    }

    private sealed class StubEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "calendar";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
