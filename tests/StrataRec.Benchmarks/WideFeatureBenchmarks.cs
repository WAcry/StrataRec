using System.Globalization;
using BenchmarkDotNet.Attributes;
using StrataRec.Core.Columns;
using StrataRec.Core.Keys;
using StrataRec.Core.Memory;
using StrataRec.Core.Types;
using StrataRec.Core.Values;
using StrataRec.Features.Local;

namespace StrataRec.Benchmarks;

/// <summary>
/// One request's read of 1,000 float32 values for each of 10,000 keys from a local table that declares them as 1,000
/// float32 features, or as one <c>list&lt;float32,1000&gt;</c> feature. A tenth of the keys are not in the table. Either
/// read takes its columns from a request memory of its own and gives them back, as a request does.
/// </summary>
[MemoryDiagnoser]
public class WideFeatureBenchmarks
{
    public const int Entities = 50_000;
    public const int Keys = 10_000;
    public const int Width = 1_000;
    private const int KeySets = 64;

    private static readonly ColumnType VectorType = ColumnType.List(StorageKind.Float32, fixedLength: Width);

    private LocalFeatureTable _table = null!;
    private long[][] _keySets = null!;
    private int _next;
    private int[] _rows = null!;
    private LocalRecordRef[] _records = null!;
    private LocalFieldRead[] _reads = null!;
    private LocalFillCounts[] _counts = null!;

    [GlobalSetup(Target = nameof(Scalars))]
    public void SetupScalars()
    {
        var fields = new List<LocalTableField>();
        for (var f = 0; f < Width; f++)
        {
            fields.Add(new LocalTableField("f" + f.ToString("D4", CultureInfo.InvariantCulture), ColumnType.Float32));
        }

        Load(fields, static (builder, values) =>
        {
            for (var f = 0; f < values.Length; f++)
            {
                builder.SetFloat32(f, values[f]);
            }
        });
        _reads = new LocalFieldRead[Width];
        _counts = new LocalFillCounts[Width];

        var memory = new RequestMemory();
        ReadScalars(memory);
        var last = (ScalarColumn<float>)_reads[Width - 1].Target;
        RequireFirstRows(last.IsValid(0), last.IsValid(1) ? last[1] : float.NaN);
        memory.Release();
    }

    [GlobalSetup(Target = nameof(Vector))]
    public void SetupVector()
    {
        Load([new LocalTableField("v", VectorType)], static (builder, values) => builder.SetFloat32List(0, values));

        var memory = new RequestMemory();
        ReadVector(memory, out var column);
        var vectors = (ListColumn<float>)column;
        RequireFirstRows(vectors.IsValid(0), vectors.IsValid(1) ? vectors.Get(1)[Width - 1] : float.NaN);
        memory.Release();
    }

    [Benchmark]
    public int Scalars()
    {
        var memory = new RequestMemory();
        var found = ReadScalars(memory);
        memory.Release();
        return found;
    }

    [Benchmark]
    public int Vector()
    {
        var memory = new RequestMemory();
        var found = ReadVector(memory, out _);
        memory.Release();
        return found;
    }

    private int ReadScalars(RequestMemory memory)
    {
        for (var f = 0; f < Width; f++)
        {
            _reads[f] = new LocalFieldRead(f, ColumnBuffer.Create(ColumnType.Float32, Keys, memory), ScalarValue.Missing);
        }

        var version = _table.Pin();
        var found = version.Lookup(NextKeys(), _records);
        version.Fill(_records, _rows, _reads, _counts);
        return found;
    }

    private int ReadVector(RequestMemory memory, out ColumnBuffer column)
    {
        column = ColumnBuffer.Create(VectorType, Keys, memory);
        var version = _table.Pin();
        var found = version.Lookup(NextKeys(), _records);
        version.Fill(0, _records, _rows, column, ScalarValue.Missing);
        return found;
    }

    private long[] NextKeys() => _keySets[_next++ & (KeySets - 1)];

    /// <summary>Of the first key set, read in setup: row 0's key is not in the table, row 1's is, and its last value is the one written.</summary>
    private void RequireFirstRows(bool firstHasValue, float secondLastValue)
    {
        var expected = (_keySets[0][1] % 1000) + (Width - 1);
        if (firstHasValue || secondLastValue != expected)
        {
            throw new InvalidOperationException($"Unexpected fill: the missing key's row has a value ({firstHasValue}), or the found key's last value is {secondLastValue}, not {expected}.");
        }
    }

    private delegate void WriteValues(RecordBuilder builder, ReadOnlySpan<float> values);

    private void Load(IReadOnlyList<LocalTableField> fields, WriteValues write)
    {
        _table = new LocalFeatureTable(
            new LocalTableSchema("wide_store", "item", EntityKeyType.Int64, LocalTableMode.Local, fields),
            new LocalFeatureTableOptions { InitialCapacity = Entities });
        var values = new float[Width];
        for (var id = 1; id <= Entities; id++)
        {
            for (var f = 0; f < Width; f++)
            {
                values[f] = (id % 1000) + f;
            }

            var builder = _table.Writer.Begin(id, version: 1);
            write(builder, values);
            builder.Commit();
        }

        var random = new Random(42);
        _keySets = new long[KeySets][];
        for (var s = 0; s < KeySets; s++)
        {
            _keySets[s] = new long[Keys];
            for (var i = 0; i < Keys; i++)
            {
                _keySets[s][i] = i % 10 == 0 ? Entities + 1 + i : 1 + random.Next(Entities);
            }
        }

        _rows = new int[Keys];
        for (var i = 0; i < Keys; i++)
        {
            _rows[i] = i;
        }

        _records = new LocalRecordRef[Keys];
    }
}
