using System.CommandLine;
using StrataRec.Artifacts.Model;
using StrataRec.Hosting.Manifests;
using StrataRec.Pipeline.Planning;

namespace StrataRec.CommandLine.Commands;

internal static class StatusCommand
{
    public static Command Create(PlanEnvironment provided, ReleaseStoreRegistry stores)
    {
        _ = provided;
        var store = new Option<string>("--store", "-s")
        {
            Description = "Release store, a directory or a URI such as s3://bucket/prefix, with the pointers nodes read ('stratarec publish' writes them).",
            Required = true,
        };
        var pipeline = new Option<string?>("--pipeline", "-p") { Description = "Only this pipeline." };
        var environment = new Option<string?>("--env", "-e") { Description = "Only this environment." };
        var format = CommonOptions.Format();
        var command = new Command("status", "Show what a store publishes: for each pipeline and environment, the manifest its pointer names, its seq, " +
            "its experiments and the experiments a stop ('stratarec revoke') removed. Exits with 1 when a pointer or its manifest cannot be read, and 2 on usage errors.")
        {
            store, pipeline, environment, format,
        };
        command.SetAction((parse, cancellationToken) => RunAsync(parse.GetValue(store)!, parse.GetValue(pipeline), parse.GetValue(environment),
            parse.GetValue(format)!, parse.InvocationConfiguration.Output, cancellationToken, parse.InvocationConfiguration.Error, stores));
        return command;
    }

    internal static async Task<int> RunAsync(
        string storeRoot, string? pipelineId, string? environment, string format, TextWriter output, CancellationToken cancellationToken, TextWriter? errors = null,
        ReleaseStoreRegistry? stores = null)
    {
        errors ??= Console.Error;
        var diagnostics = new DiagnosticBag();
        if (CommonOptions.OpenStore(stores ?? ReleaseStoreRegistry.CreateDefault(), storeRoot, diagnostics) is not { } store)
        {
            Output.Diagnostics(diagnostics.Items, format, errors);
            return 2;
        }

        try
        {
            store.PointerLocation(pipelineId ?? "pipeline", environment ?? "environment");
        }
        catch (ArgumentException ex)
        {
            diagnostics.Error("POINTER_NAME_INVALID", ex.ParamName == "environment" ? "--env" : "--pipeline", string.Empty, ex.Message,
                ReleaseStoreLayout.NameHint);
            Output.Diagnostics(diagnostics.Items, format, errors);
            return 2;
        }

        IReadOnlyList<PointerFile> listed;
        try
        {
            listed = await store.ListPointersAsync(environment, cancellationToken).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException ex)
        {
            diagnostics.Error("STORE_NOT_FOUND", "--store", string.Empty, ex.Message,
                "pass the store 'stratarec build --store' and 'stratarec publish --store' write");
            Output.Diagnostics(diagnostics.Items, format, errors);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Error("STORE_UNREADABLE", "--store", string.Empty, ex.Message, "check that this process may list the store");
            Output.Diagnostics(diagnostics.Items, format, errors);
            return 1;
        }

        var releases = new List<Release>();
        foreach (var file in listed)
        {
            if (pipelineId is not null && file.PipelineId.Length > 0 && file.PipelineId != pipelineId)
            {
                continue; // a directory that cannot be listed may hold the pipeline: it is reported
            }

            if (file.Error is { } error)
            {
                diagnostics.Error("POINTER_UNREADABLE", file.Location, string.Empty, error, "fix or remove it: nodes cannot read what it publishes");
                continue;
            }

            var (pipeline, env, path) = (file.PipelineId, file.Environment, file.Location);
            var (read, _, pointed) = await PublishedRelease.ReadAsync(store, pipeline, env, "what it publishes", null, diagnostics, cancellationToken)
                .ConfigureAwait(false);
            if (read && pointed is { } published)
            {
                releases.Add(new Release(pipeline, env, path, published.Id, published.Manifest));
            }
        }

        if (diagnostics.Items.Count > 0)
        {
            Output.Diagnostics(diagnostics.Items, format, errors);
        }

        if (format == "json")
        {
            output.WriteLine(Output.ToJson(json => WriteJson(json, releases)));
        }
        else if (releases.Count == 0 && !diagnostics.HasErrors)
        {
            output.WriteLine(pipelineId is null && environment is null
                ? $"nothing is published in {store.Location}"
                : $"nothing is published in {store.Location} for {Filter(pipelineId, environment)}");
        }
        else
        {
            WriteText(output, releases);
        }

        return diagnostics.HasErrors ? 1 : 0;
    }

    private static string Filter(string? pipelineId, string? environment) => (pipelineId, environment) switch
    {
        ({ } p, { } e) => $"pipeline '{p}' in environment '{e}'",
        ({ } p, null) => $"pipeline '{p}'",
        _ => $"environment '{environment}'",
    };

    private static void WriteText(TextWriter output, List<Release> releases)
    {
        foreach (var release in releases)
        {
            var manifest = release.Manifest;
            output.WriteLine($"{release.PipelineId} ({release.Environment}): {release.Id}");
            output.WriteLine($"  seq          {manifest.Seq}");
            if (manifest.Previous is { } previous)
            {
                output.WriteLine($"  previous     {previous}");
            }

            output.WriteLine($"  experiments  {Experiments(manifest)}");
            var stopped = Stops(manifest);
            if (stopped.Count > 0)
            {
                var revoked = new List<string>(stopped.Count);
                foreach (var (name, stop) in stopped)
                {
                    revoked.Add($"{name} (by seq {stop.Seq})");
                }

                output.WriteLine($"  revoked      {string.Join(", ", revoked)}: 'stratarec build' keeps them out until they change");
            }

            output.WriteLine($"  pointer      {release.Pointer}");
        }
    }

    private static string Experiments(ReleaseManifest manifest)
    {
        if (manifest.Experiments.Count == 0)
        {
            return "(none)";
        }

        var names = new List<string>(manifest.Experiments.Keys);
        names.Sort(StringComparer.Ordinal);
        var described = new List<string>(names.Count);
        foreach (var name in names)
        {
            var entry = manifest.Experiments[name];
            described.Add(entry.YieldsTo is { Count: > 0 } yieldsTo
                ? $"{name} (layer {entry.Layer}, yields to {string.Join(", ", yieldsTo)})"
                : $"{name} (layer {entry.Layer})");
        }

        return string.Join(", ", described);
    }

    private static void WriteJson(System.Text.Json.Utf8JsonWriter json, List<Release> releases)
    {
        json.WriteStartObject();
        json.WriteStartArray("published");
        foreach (var release in releases)
        {
            var manifest = release.Manifest;
            json.WriteStartObject();
            json.WriteString("pipeline_id", release.PipelineId);
            json.WriteString("environment", release.Environment);
            json.WriteString("pointer", release.Pointer);
            json.WriteString("manifest", release.Id);
            json.WriteNumber("seq", manifest.Seq);
            if (manifest.Previous is { } previous)
            {
                json.WriteString("previous", previous);
            }
            else
            {
                json.WriteNull("previous");
            }

            var names = new List<string>(manifest.Experiments.Keys);
            names.Sort(StringComparer.Ordinal);
            json.WriteStartObject("experiments");
            foreach (var name in names)
            {
                json.WriteStartObject(name);
                json.WriteString("layer", manifest.Experiments[name].Layer);
                if (manifest.Experiments[name].YieldsTo is { Count: > 0 } yieldsTo)
                {
                    json.WriteStartArray("yields_to");
                    foreach (var to in yieldsTo)
                    {
                        json.WriteStringValue(to);
                    }

                    json.WriteEndArray();
                }

                json.WriteString("artifact", manifest.Experiments[name].Artifact);
                json.WriteEndObject();
            }

            json.WriteEndObject();
            json.WriteStartArray("revoked");
            foreach (var (name, revocation) in Stops(manifest))
            {
                json.WriteStartObject();
                json.WriteString("experiment", name);
                json.WriteNumber("seq", revocation.Seq);
                json.WriteString("artifact", revocation.Artifact);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private sealed record Release(string PipelineId, string Environment, string Pointer, string Id, ReleaseManifest Manifest);

    private static List<(string Name, RevokedExperiment Stop)> Stops(ReleaseManifest manifest)
    {
        var names = new List<string>(manifest.Revoked.Keys);
        names.Sort(StringComparer.Ordinal);
        var stops = new List<(string, RevokedExperiment)>(names.Count);
        foreach (var name in names)
        {
            if (manifest.TryGetStop(name, out var stop))
            {
                stops.Add((name, stop));
            }
        }

        return stops;
    }
}
