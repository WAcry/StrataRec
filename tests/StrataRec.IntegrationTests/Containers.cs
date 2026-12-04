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

    /// <summary>Starts <paramref name="image"/> with its <paramref name="port"/> published on the loopback, on <paramref name="hostPort"/> or a free port when 0; returns host:port.</summary>
    public string Start(string image, int port, int hostPort = 0, IReadOnlyList<string>? environment = null, params string[] command)
    {
        List<string> arguments = ["run", "-d", "--rm", "-p", hostPort == 0 ? $"127.0.0.1::{port}" : $"127.0.0.1:{hostPort}:{port}"];
        foreach (var variable in environment ?? [])
        {
            arguments.Add("-e");
            arguments.Add(variable);
        }

        arguments.Add(image);
        arguments.AddRange(command);
        var run = Docker([.. arguments]);
        Assert.True(run.ExitCode == 0, $"docker run {image} failed: {run.Error}");
        var container = run.Output.Trim();
        _started.Add(container);
        var published = Docker("port", container, port + "/tcp");
        Assert.True(published.ExitCode == 0, "docker port failed: " + published.Error);
        return published.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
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
