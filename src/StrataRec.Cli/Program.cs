using StrataRec.CommandLine;
using StrataRec.Features.Cache;
using StrataRec.Elasticsearch;
using StrataRec.Hosting.Manifests;
using StrataRec.Kafka;
using StrataRec.KServe;
using StrataRec.Llm;
using StrataRec.Pipeline.Operators;
using StrataRec.Pipeline.Planning;
using StrataRec.Redis;
using StrataRec.S3;

namespace StrataRec.Cli;

/// <summary>
/// <c>stratarec</c>: create, validate, build, explain, diff and run configurations locally, with the
/// components this tool ships. The commands are <see cref="StrataRecCommandLine"/>'s; a binary with components of its
/// own runs the same commands with them.
/// </summary>
public static class Program
{
    public static Task<int> Main(string[] args) => StrataRecCommandLine.InvokeAsync(args, CreateEnvironment(), releaseStores: CreateReleaseStores());

    /// <summary>
    /// What the tool provides to plans: the built-in operators and binding types, <c>redis@1</c> for distributed caches,
    /// <c>s3_snapshot@1</c> for table snapshots in S3, <c>kserve_v2@1</c> for models served over the Open Inference
    /// Protocol, <c>kafka@1</c> for tables kept up to date from a topic, <c>elasticsearch@1</c> for recall from a search
    /// index and the generative operators of StrataRec.Llm. <c>operators</c> and <c>schema</c> list exactly these.
    /// </summary>
    public static PlanEnvironment CreateEnvironment() => new()
    {
        Operators = OperatorRegistry.CreateDefault().AddLlm(),
        Bindings = PlanEnvironment.DefaultBindings().AddRedis().AddS3().AddKServe().AddKafka().AddElasticsearch(),
    };

    /// <summary>What <c>--store</c> opens: a directory, or <c>s3://bucket/prefix</c> with the AWS SDK's default configuration.</summary>
    public static ReleaseStoreRegistry CreateReleaseStores() => ReleaseStoreRegistry.CreateDefault().AddS3();
}
