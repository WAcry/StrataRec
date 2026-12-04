using System.CommandLine;
using StrataRec.Artifacts.Model;
using StrataRec.Hosting.Manifests;
using StrataRec.Pipeline.Planning;

namespace StrataRec.CommandLine.Commands;

internal static class PublishCommand
{
    public static Command Create(PlanEnvironment provided, ReleaseStoreRegistry stores)
    {
        var manifest = new Argument<string>("manifest")
        {
            Description = "The manifest to publish: its content id (sha256:<hex>) in --store, or a manifest file, which is stored there first.",
        };
        var store = new Option<string>("--store", "-s")
        {
            Description = "Release store ('stratarec build --store'), a directory or a URI such as s3://bucket/prefix: its blobs, and the pointers nodes read.",
            Required = true,
        };
        var format = CommonOptions.Format();
        var command = new Command("publish", "Point the manifest's pipeline and environment at it, for nodes serving releases to load. " +
            "Exits with 1 when the manifest or its artifacts cannot be read, its seq is not newer or the store cannot be written, and 2 on usage errors.")
        {
            manifest, store, format,
        };
        command.SetAction((parse, cancellationToken) => RunAsync(provided, parse.GetValue(manifest)!, parse.GetValue(store)!, parse.GetValue(format)!,
            parse.InvocationConfiguration.Output, cancellationToken, parse.InvocationConfiguration.Error, stores));
        return command;
    }

    internal static async Task<int> RunAsync(
        PlanEnvironment provided, string manifestRef, string storeRoot, string format, TextWriter output, CancellationToken cancellationToken,
        TextWriter? errors = null, ReleaseStoreRegistry? stores = null)
    {
        errors ??= Console.Error;
        var diagnostics = new DiagnosticBag();
        if (ConfigRef.Manifest(manifestRef, storeRoot, "manifest", diagnostics, provided, stores ?? ReleaseStoreRegistry.CreateDefault()) is not { } reference)
        {
            Output.Diagnostics(diagnostics.Items, format, errors);
            return 2;
        }

        Published? published;
        try
        {
            published = await PublishAsync(reference, diagnostics, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Output.StoreUnwritable(ex, diagnostics); // what it reads is reported where it is read
            published = null;
        }

        if (published is not { } done)
        {
            Output.Diagnostics(diagnostics.Items, format, errors);
            return 1;
        }

        if (format == "json")
        {
            output.WriteLine(Output.ToJson(json =>
            {
                json.WriteStartObject();
                json.WriteString("pipeline_id", done.Manifest.PipelineId);
                json.WriteString("environment", done.Manifest.Environment);
                json.WriteString("pointer", done.Pointer);
                if (done.Previous is { } previous)
                {
                    json.WriteStartObject("previous");
                    json.WriteString("manifest", previous.Id);
                    json.WriteNumber("seq", previous.Seq);
                    json.WriteEndObject();
                }
                else
                {
                    json.WriteNull("previous");
                }

                json.WriteString("manifest", done.Id);
                json.WriteNumber("seq", done.Manifest.Seq);
                json.WriteBoolean("changed", !done.Unchanged);
                json.WriteEndObject();
            }));
        }
        else
        {
            var previous = done.Previous is { } p ? $"{p.Id} (seq {p.Seq})" : "(none)";
            output.WriteLine(done.Unchanged
                ? $"{done.Manifest.PipelineId} ({done.Manifest.Environment}): {done.Id} (seq {done.Manifest.Seq}) is published already"
                : $"{done.Manifest.PipelineId} ({done.Manifest.Environment}): {previous} -> {done.Id} (seq {done.Manifest.Seq})");
            output.WriteLine($"pointer {done.Pointer}");
        }

        return 0;
    }

    private static async Task<Published?> PublishAsync(ConfigRef reference, DiagnosticBag diagnostics, CancellationToken cancellationToken)
    {
        if (await reference.ReadManifestAsync(diagnostics, cancellationToken).ConfigureAwait(false) is not { } read)
        {
            return null;
        }

        var (manifest, id, store) = read;

        // Read as a node reads it, so a pointer never names a manifest a node cannot load for want of an artifact.
        if (await ManifestBuilder.LoadAsync(manifest, id, store, diagnostics, cancellationToken).ConfigureAwait(false) is null)
        {
            return null;
        }

        var pointers = reference.Store!;
        string path;
        try
        {
            path = pointers.PointerLocation(manifest.PipelineId, manifest.Environment);
        }
        catch (ArgumentException ex)
        {
            diagnostics.Error("MANIFEST_POINTER_NAME", Label(id), ex.ParamName == "environment" ? "/environment" : "/pipeline_id", ex.Message,
                ReleaseStoreLayout.NameHint);
            return null;
        }

        (string Id, long Seq)? previous = null;
        var (readPointer, pointer, pointed) = await PublishedRelease.ReadAsync(pointers, manifest.PipelineId, manifest.Environment,
            "the sequence of what is published", "or delete the pointer to publish without comparing with the manifest it names", diagnostics, cancellationToken)
            .ConfigureAwait(false);
        if (!readPointer)
        {
            return null;
        }

        if (pointed is { } last)
        {
            var (current, published) = last;
            previous = (current, published.Seq);
            if (current == id)
            {
                return new Published(manifest, id, path, previous, Unchanged: true);
            }

            if (manifest.Seq <= published.Seq)
            {
                diagnostics.Error("PUBLISH_NOT_NEWER", Label(id), "/seq",
                    $"Sequence {manifest.Seq} is not greater than {published.Seq}, the sequence of '{current}', which the pointer of pipeline "
                    + $"'{manifest.PipelineId}' in environment '{manifest.Environment}' names now: nodes would not take it as newer.",
                    published.Seq >= BuildCommand.MaxSeq
                        ? "sequence numbers end there (2^53 - 1, the largest safe integer), and nodes that applied it take nothing lower: " +
                          "release under another environment name"
                        : $"build it again without --seq, which makes the next release of what is published, or with --seq {published.Seq + 1} or higher; " +
                          "a rollback is a new build too");
                return null;
            }
        }

        if (reference.Kind == ConfigRefKind.ManifestFile)
        {
            var stored = await store.PutAsync(ArtifactSerializer.ToNode(manifest), cancellationToken).ConfigureAwait(false);
            if (stored != id)
            {
                throw new InvalidOperationException($"The manifest was stored as '{stored}', not under its id '{id}'.");
            }
        }

        if (!await pointers.TryWritePointerAsync(manifest.PipelineId, manifest.Environment, id, pointer, cancellationToken).ConfigureAwait(false))
        {
            PublishedRelease.Conflict(path, Label(id), "publish", diagnostics);
            return null;
        }

        return new Published(manifest, id, path, previous);
    }

    private static string Label(string id) => "manifest:" + id;

    private sealed record Published(ReleaseManifest Manifest, string Id, string Pointer, (string Id, long Seq)? Previous, bool Unchanged = false);
}
