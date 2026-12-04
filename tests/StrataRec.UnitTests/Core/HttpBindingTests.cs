using System.Text.Json;
using StrataRec.Core.Bindings;

namespace StrataRec.UnitTests.Core;

public sealed class HttpBindingTests
{
    [Theory]
    [InlineData("http://svc:8080", false, null)]
    [InlineData("https://svc/base/", true, null)]
    [InlineData("svc:8080", false, "is not an http:// or https:// URI")]
    [InlineData("grpc://svc:8080", false, "is not an http:// or https:// URI")]
    [InlineData("http://admin:p4ss@svc:8080", false, "has a user name, a query or a fragment")]
    [InlineData("http://svc:8080/?token=p4ss", false, "has a user name, a query or a fragment")]
    [InlineData("http://svc:8080/#p4ss", false, "has a user name, a query or a fragment")]
    [InlineData("http://svc:8080/v2", false, "has a path")]
    public void AnEndpoint_IsAnHttpUrl_WithoutACredential_AndWithAPathOnlyWhereTheBindingTakesOne(string endpoint, bool path, string? error)
    {
        var bound = Record.Exception(() => HttpEndpoint.Bind(endpoint, "write it as http://host:port", path));

        if (error is null)
        {
            Assert.Null(bound);
            return;
        }

        var refused = Assert.IsType<BindingException>(bound);
        Assert.Equal(("/endpoint", true), (refused.Pointer, refused.Confidential));
        Assert.Contains(error, refused.Reason, StringComparison.Ordinal);
        Assert.Contains("http://host:port", refused.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("p4ss", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("authorization", "Bearer p4ss", "secret://<name>")]
    [InlineData("x-key", "secret://", "secret://<name>")]
    [InlineData("Authorization", "secret://k", "lowercase")]
    [InlineData("x key", "v", "lowercase")]
    [InlineData("proxy-authorization", "secret://k", "sets itself")]
    [InlineData("connection", "close", "sets itself")]
    [InlineData("upgrade", "h2c", "sets itself")]
    [InlineData("te", "trailers", "sets itself")]
    [InlineData("host", "svc", "sets itself")]
    [InlineData("accept", "text/plain", "sets itself")]
    [InlineData("content-language", "en", "request header")]
    [InlineData("x-a", "a\u0000b", "visible ASCII")]
    [InlineData("x-a", "a\r\nx-admin: 1", "visible ASCII")]
    public void AHeader_IsALowercaseRequestHeaderTheClientDoesNotSet_AndACredentialIsASecret(string name, string value, string hint)
    {
        var refused = Assert.Throws<BindingException>(() => BindingHeaders.Bind(new Dictionary<string, string> { [name] = value }, Context(), static n => n == "accept"));

        Assert.Equal(("/headers/" + name, true), (refused.Pointer, refused.Confidential));
        Assert.Contains(hint, refused.Reason + " " + refused.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("p4ss", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headers_AreSentAsWritten_OrAsTheirSecretsWholeValue()
    {
        var headers = BindingHeaders.Bind(
            new Dictionary<string, string> { ["x-tenant"] = "rec", ["authorization"] = "secret://key", ["x-trace"] = "secret://trace" },
            Context(("key", "Bearer t0k3n"), ("trace", "on")));

        var resolved = await headers.ResolveAsync(TestContext.Current.CancellationToken);

        Assert.Equal([("authorization", "Bearer t0k3n"), ("x-tenant", "rec"), ("x-trace", "on")], resolved.OrderBy(h => h.Name, StringComparer.Ordinal));
    }

    private static BindingContext Context(params (string Name, string Value)[] secrets) =>
        new("svc", new Dictionary<string, JsonElement>(), BindingContext.PinBaseDirectory(null), new Secrets(secrets));

    private sealed class Secrets((string Name, string Value)[] secrets) : ISecretResolver
    {
        public ValueTask<string?> ResolveAsync(string name, CancellationToken cancellationToken)
        {
            foreach (var (n, v) in secrets)
            {
                if (n == name)
                {
                    return ValueTask.FromResult<string?>(v);
                }
            }

            return ValueTask.FromResult<string?>(null);
        }
    }
}
