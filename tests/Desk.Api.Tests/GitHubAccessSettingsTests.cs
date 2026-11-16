using Desk.Api.RepoAccess;
using Microsoft.Extensions.Configuration;

namespace Desk.Api.Tests;

/// <summary>ADR-0035: half-configured Enabled fails at start-up, not on a visitor's click.</summary>
public class GitHubAccessSettingsTests
{
    private static GitHubAccessSettings Valid(
        string? clientId = null,
        string? clientSecret = null,
        string? callbackUrl = null,
        string? repository = null,
        string? intakeRepository = null,
        string[]? returnUrls = null,
        string? webBaseUrl = null,
        string? apiBaseUrl = null) => new()
        {
            Enabled = true,
            ClientId = clientId ?? "Iv1.test",
            ClientSecret = clientSecret ?? "not-a-real-secret",
            CallbackUrl = callbackUrl ?? "https://api.example/api/repo-access/github/callback",
            Repository = repository ?? "labs/private-repo",
            IntakeRepository = intakeRepository ?? "me/intake",
            ReturnUrls = returnUrls ?? ["https://web.example/app/"],
            WebBaseUrl = webBaseUrl ?? "https://github.com/",
            ApiBaseUrl = apiBaseUrl ?? "https://api.github.com/",
        };

    [Fact]
    public void A_complete_section_passes() => Valid().Validate();

    [Fact]
    public void Read_returns_defaults_when_the_section_is_missing()
    {
        var settings = GitHubAccessSettings.Read(new ConfigurationBuilder().Build());
        Assert.False(settings.Enabled);
        Assert.Empty(settings.ClientId);
        Assert.Equal("https://github.com/", settings.WebBase.ToString());
        Assert.Equal("https://api.github.com/", settings.ApiBase.ToString());
    }

    [Theory]
    [InlineData("https://github.com", "https://github.com/")]
    [InlineData("https://github.com/", "https://github.com/")]
    public void WebBase_and_ApiBase_add_a_trailing_slash(string input, string expected)
    {
        var settings = Valid(webBaseUrl: input, apiBaseUrl: input);
        Assert.Equal(expected, settings.WebBase.ToString());
        Assert.Equal(expected, settings.ApiBase.ToString());
    }

    [Theory]
    [InlineData("ClientId", "")]
    [InlineData("ClientSecret", "")]
    [InlineData("CallbackUrl", "not-a-url")]
    [InlineData("CallbackUrl", "/relative")]
    [InlineData("CallbackUrl", "http://desk-api.example/api/repo-access/github/callback")]
    [InlineData("Repository", "not-owner-name")]
    [InlineData("Repository", "o/r/extra")]
    [InlineData("IntakeRepository", "")]
    [InlineData("WebBaseUrl", "http://evil.example/")]
    [InlineData("ApiBaseUrl", "ftp://api.example/")]
    public void Incomplete_fields_fail_Validate(string field, string value)
    {
        var settings = field switch
        {
            "ClientId" => Valid(clientId: value),
            "ClientSecret" => Valid(clientSecret: value),
            "CallbackUrl" => Valid(callbackUrl: value),
            "Repository" => Valid(repository: value),
            "IntakeRepository" => Valid(intakeRepository: value),
            "WebBaseUrl" => Valid(webBaseUrl: value),
            "ApiBaseUrl" => Valid(apiBaseUrl: value),
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };
        var error = Assert.Throws<InvalidOperationException>(settings.Validate);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_ReturnUrls_list_fails()
    {
        var error = Assert.Throws<InvalidOperationException>(Valid(returnUrls: []).Validate);
        Assert.Contains("ReturnUrls", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://web.example/#frag")]
    [InlineData("not-a-url")]
    [InlineData("/relative")]
    [InlineData("http://web.example/app/")]
    public void A_bad_ReturnUrls_entry_fails(string url)
    {
        var error = Assert.Throws<InvalidOperationException>(Valid(returnUrls: [url]).Validate);
        Assert.Contains(url, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Loopback_http_is_allowed_for_a_local_callback_and_return_URL() =>
        Valid(callbackUrl: "http://localhost:8080/api/repo-access/github/callback", returnUrls: ["http://127.0.0.1:4200/"]).Validate();

    [Fact]
    public void Loopback_http_is_allowed_for_the_fake_GitHub_bases() =>
        Valid(webBaseUrl: "http://localhost:9/gh/", apiBaseUrl: "http://127.0.0.1:9/api/").Validate();

    [Fact]
    public void A_non_absolute_WebBaseUrl_fails()
    {
        var error = Assert.Throws<InvalidOperationException>(Valid(webBaseUrl: "not a uri").Validate);
        Assert.Contains("WebBaseUrl", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Http_on_a_non_loopback_host_fails_for_ApiBaseUrl()
    {
        var error = Assert.Throws<InvalidOperationException>(
            Valid(apiBaseUrl: "http://api.example/").Validate);
        Assert.Contains("ApiBaseUrl", error.Message, StringComparison.Ordinal);
    }
}
