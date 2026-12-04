using System.CommandLine;
using System.CommandLine.Invocation;
using StrataRec.CommandLine.Commands;
using StrataRec.Hosting.Manifests;
using StrataRec.Pipeline.Planning;

namespace StrataRec.CommandLine;

/// <summary>
/// The <c>stratarec</c> commands, run with the components of the binary that calls them. The <c>stratarec</c> tool is
/// one caller, with the components it ships; a host binary is another, with its own, so a workspace that names the
/// host's operators, connectors or clients is validated, explained, run and replayed by the binary that serves it, and
/// <c>schema</c>, <c>operators</c> and the schemas <c>init</c> writes describe that binary's components.
/// </summary>
/// <remarks>
/// <para>Output is plain text for people or <c>--format json</c> for CI and agents; the exit code is 0 on success, 1 on
/// configuration errors and 2 on usage errors; <c>diff</c> follows diff(1): 0 when nothing differs, 1 when something
/// does, 2 on any error.</para>
/// <para>A host offers them under a word of its own, e.g. <c>dotnet run -- stratarec validate -c config</c>:</para>
/// <code>
/// if (args is ["stratarec", ..])
/// {
///     return await StrataRecCommandLine.InvokeAsync(args[1..], MyEnvironment.Create());
/// }
/// </code>
/// </remarks>
public static class StrataRecCommandLine
{
    /// <summary>
    /// Runs one command, as the <c>stratarec</c> tool would with <paramref name="args"/>; returns its exit code. A
    /// command line that does not parse (an unknown option, an option without its value) prints the errors and the
    /// command's help and exits with 2, the code of a usage error: 1 means the configuration has errors, or for
    /// <c>diff</c> that something differs.
    /// </summary>
    /// <param name="args">The command line after the program's name, e.g. <c>["validate", "-c", "config"]</c>.</param>
    /// <param name="environment">What the calling binary provides to plans: its operators, connectors, service clients,
    /// update sources and cache stores. Each command places it in the workspace it reads (the <c>-c</c> directory, or
    /// none for a release manifest, whose relative paths resolve against the current directory), so the environment's
    /// own <see cref="PlanEnvironment.BaseDirectory"/> is not used.</param>
    /// <param name="output">Where results go; standard output by default.</param>
    /// <param name="error">Where diagnostics, usage errors and progress go; standard error by default.</param>
    /// <param name="cancellationToken">Cancels the command (as Ctrl-C does).</param>
    /// <param name="releaseStores">Opens the release stores <c>--store</c> names: local directories, and the URI schemes
    /// the binary added (<c>s3://</c> with StrataRec.S3); <see cref="ReleaseStoreRegistry.CreateDefault"/> when null.</param>
    public static Task<int> InvokeAsync(
        IReadOnlyList<string> args, PlanEnvironment environment, TextWriter? output = null, TextWriter? error = null, CancellationToken cancellationToken = default,
        ReleaseStoreRegistry? releaseStores = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(environment);
        var configuration = new InvocationConfiguration();
        if (output is not null)
        {
            configuration.Output = output;
        }

        if (error is not null)
        {
            configuration.Error = error;
        }

        return Invoke(CreateRootCommand(environment, releaseStores).Parse(args), configuration, cancellationToken);
    }

    private static async Task<int> Invoke(ParseResult parse, InvocationConfiguration configuration, CancellationToken cancellationToken)
    {
        // Without a command, the help is the list of commands, which is the answer.
        var command = parse.CommandResult.Command;
        var errors = command is RootCommand ? null : parse.Action as ParseErrorAction;
        if (errors is not null)
        {
            errors.ShowHelp = false;
        }

        var code = await parse.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
        if (parse.Errors.Count == 0)
        {
            return code;
        }

        if (errors is not null)
        {
            configuration.Error.WriteLine($"See 'stratarec {command.Name} --help' for the usage.");
        }

        return 2;
    }

    /// <summary>
    /// The command tree, for a binary that adds the commands to a command line of its own (as a subcommand) or invokes it
    /// with options of its own. Each command writes to the invocation's <see cref="InvocationConfiguration.Output"/> and
    /// <see cref="InvocationConfiguration.Error"/>.
    /// </summary>
    /// <param name="environment">As for <see cref="InvokeAsync"/>.</param>
    /// <param name="releaseStores">As for <see cref="InvokeAsync"/>.</param>
    public static RootCommand CreateRootCommand(PlanEnvironment environment, ReleaseStoreRegistry? releaseStores = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var stores = releaseStores ?? ReleaseStoreRegistry.CreateDefault();
        var root = new RootCommand("StrataRec: columnar recommendation pipelines with multi-layer experiments.");
        root.Add(InitCommand.Create(environment));
        root.Add(ValidateCommand.Create(environment));
        root.Add(BuildCommand.Create(environment, stores));
        root.Add(PublishCommand.Create(environment, stores));
        root.Add(RevokeCommand.Create(environment, stores));
        root.Add(StatusCommand.Create(environment, stores));
        root.Add(ExplainPlanCommand.Create(environment, stores));
        root.Add(RunCommand.Create(environment, stores));
        root.Add(ReplayCommand.Create(environment, stores));
        root.Add(CompareCommand.Create(environment, stores));
        root.Add(DiffCommand.Create(environment, stores));
        root.Add(SchemaCommand.Create(environment));
        root.Add(OperatorsCommand.Create(environment));
        return root;
    }
}
