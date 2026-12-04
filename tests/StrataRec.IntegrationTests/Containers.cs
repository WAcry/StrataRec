using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace StrataRec.IntegrationTests;

/// <summary>
/// The containers a fixture of the tests against real services starts through docker, each published on a loopback
/// port and removed when the fixture is disposed.
/// </summary>
public sealed class Containers : IDisposable
{
    private static readonly Lazy<bool> DockerRuns = new(() => Docker("info", "--format", "{{.ServerVersion}}").ExitCode == 0);

    private readonly List<string> _started = new();

    public static bool DockerAvailable => DockerRuns.Value;

    /// <summary>The value of <paramref name="variable"/>, the service a run names to test against; null when it names none.</summary>
    public static string? Named(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : null;

    /// <summary>Why the tests of a service cannot run here (no <paramref name="variable"/>, and no docker), or null when they can.</summary>
    public static string? Unavailable(string variable, string service, string value, string image) => Named(variable) is not null || DockerAvailable
        ? null
        : $"no {service} to test against: set {variable}={value}, or make docker available to start {image}";

    /// <summary>A loopback port nothing listens on, for a service that has to know its published port before it starts.</summary>
    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Starts <paramref name="image"/> with its <paramref name="port"/> published on a free loopback port; returns host:port.</summary>
    public string Start(string image, int port, IReadOnlyList<string>? environment = null, params string[] command)
    {
        var (endpoint, error) = TryStart(image, port, $"127.0.0.1::{port}", environment ?? [], command);
        Assert.True(endpoint is not null, $"docker run {image} failed: {error}");
        return endpoint;
    }

    /// <summary>
    /// Starts <paramref name="image"/>, whose service listens on a free port that is the same inside the container and
    /// out, with the <paramref name="environment"/> of that port; returns host:port. A port taken between finding it free
    /// and docker binding it is given up for another.
    /// </summary>
    public string StartOnSamePort(string image, Func<int, IReadOnlyList<string>> environment)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = FreePort();
            var (endpoint, error) = TryStart(image, port, $"127.0.0.1:{port}:{port}", environment(port), []);
            if (endpoint is not null || attempt == 3 || !error.Contains("address already in use", StringComparison.Ordinal))
            {
                Assert.True(endpoint is not null, $"docker run {image} failed: {error}");
                return endpoint;
            }
        }
    }

    /// <summary>A service accepts calls a while after its container starts: retries <paramref name="attempt"/> until it succeeds, within <paramref name="within"/>.</summary>
    public static async Task<T> ReadyAsync<T>(Func<Task<T>> attempt, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (true)
        {
            try
            {
                return await attempt();
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }
    }

    public void Dispose()
    {
        foreach (var container in _started)
        {
            Docker("rm", "-f", container);
        }
    }

    private (string? Endpoint, string Error) TryStart(string image, int port, string publish, IReadOnlyList<string> environment, string[] command)
    {
        List<string> arguments = ["run", "-d", "--rm", "-p", publish];
        foreach (var variable in environment)
        {
            arguments.Add("-e");
            arguments.Add(variable);
        }

        arguments.Add(image);
        arguments.AddRange(command);
        var run = Docker([.. arguments]);
        if (run.Output.Trim() is { Length: > 0 } container)
        {
            _started.Add(container); // created, if not started: removed at the end either way
        }

        if (run.ExitCode != 0)
        {
            return (null, run.Error);
        }

        var published = Docker("port", run.Output.Trim(), port + "/tcp");
        return published.ExitCode == 0
            ? (published.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0], string.Empty)
            : (null, "docker port failed: " + published.Error);
    }

    private static (int ExitCode, string Output, string Error) Docker(params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromMinutes(10))) // a run pulls its image first
            {
                process.Kill();
                return (-1, string.Empty, "docker " + arguments[0] + " did not finish");
            }

            return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
        catch (Win32Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }
}
