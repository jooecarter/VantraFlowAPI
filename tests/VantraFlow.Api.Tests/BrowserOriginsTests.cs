using Microsoft.Extensions.Configuration;
using VantraFlow.Api.Shared;
using Xunit;

namespace VantraFlow.Api.Tests;

public class BrowserOriginsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

    [Fact]
    public void AddsTheAppBaseUrlToTheListedOrigins()
    {
        var got = BrowserOrigins.From(Config(("Cors:AllowedOrigins:0", "https://old.example.com"), ("App:BaseUrl", "https://flow.example.com/")));
        Assert.Equal(["https://old.example.com", "https://flow.example.com"], got);
    }

    [Fact]
    public void DropsDuplicatesPathsAndNonWebAddresses()
    {
        var got = BrowserOrigins.From(Config(
            ("Cors:AllowedOrigins:0", "https://flow.example.com/"),
            ("Cors:AllowedOrigins:1", "ftp://files.example.com"),
            ("Cors:AllowedOrigins:2", "not a url"),
            ("App:BaseUrl", "https://FLOW.example.com/app")));
        Assert.Equal(["https://flow.example.com"], got);
    }

    [Fact]
    public void FallsBackToTheLocalAppWhenNothingIsConfigured()
    {
        Assert.Equal(["http://localhost:5195"], BrowserOrigins.From(Config()));
    }
}
