using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Google.Protobuf;
using Inference;
using StrataRec.Core.Services;

namespace StrataRec.KServe;

/// <summary>
/// The tensors of the Open Inference Protocol as StrataRec's: each datatype that is a declared column type's, and the
/// raw form of their contents (little-endian elements; a BYTES element is its length as 4 little-endian bytes, then its
/// bytes).
/// </summary>
internal static class KServeTensors
{
    public const string Supported = "BOOL, INT32, INT64, FP32, FP64 or BYTES";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryParse(string datatype, out TensorElementType type)
    {
        type = datatype switch
        {
            "BOOL" => TensorElementType.Bool,
            "INT32" => TensorElementType.Int32,
            "INT64" => TensorElementType.Int64,
            "FP32" => TensorElementType.Float32,
            "FP64" => TensorElementType.Float64,
            "BYTES" => TensorElementType.String,
            _ => 0,
        };
        return type != 0;
    }

    public static string Datatype(TensorElementType type) => type switch
    {
        TensorElementType.Bool => "BOOL",
        TensorElementType.Int32 => "INT32",
        TensorElementType.Int64 => "INT64",
        TensorElementType.Float32 => "FP32",
        TensorElementType.Float64 => "FP64",
        TensorElementType.String => "BYTES",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Text is no tensor."),
    };

    /// <summary>The bytes of <paramref name="values"/> in raw form; null when a string is not Unicode, which UTF-8 cannot hold.</summary>
    public static int? RawLength(TensorValues values) => values.ElementType switch
    {
        TensorElementType.Bool => values.Length,
        TensorElementType.Int32 or TensorElementType.Float32 => values.Length * 4,
        TensorElementType.Int64 or TensorElementType.Float64 => values.Length * 8,
        _ => StringsLength(values.String.Span),
    };

    /// <summary>Writes <paramref name="values"/> in raw form at the start of <paramref name="destination"/>, which holds at least
    /// <see cref="RawLength"/> bytes; returns that length.</summary>
    public static int WriteRaw(TensorValues values, Span<byte> destination)
    {
        switch (values.ElementType)
        {
            case TensorElementType.Bool:
                var bools = values.Bool.Span;
                for (var i = 0; i < bools.Length; i++)
                {
                    destination[i] = bools[i] ? (byte)1 : (byte)0;
                }

                return bools.Length;
            case TensorElementType.Int32:
                return Copy(MemoryMarshal.AsBytes(values.Int32.Span), destination);
            case TensorElementType.Int64:
                return Copy(MemoryMarshal.AsBytes(values.Int64.Span), destination);
            case TensorElementType.Float32:
                return Copy(MemoryMarshal.AsBytes(values.Float32.Span), destination);
            case TensorElementType.Float64:
                return Copy(MemoryMarshal.AsBytes(values.Float64.Span), destination);
            default:
                var at = 0;
                foreach (var text in values.String.Span)
                {
                    var length = Utf8.GetBytes(text, destination[(at + 4)..]);
                    BinaryPrimitives.WriteInt32LittleEndian(destination[at..], length);
                    at += 4 + length;
                }

                return at;
        }

        static int Copy(ReadOnlySpan<byte> bytes, Span<byte> destination)
        {
            bytes.CopyTo(destination);
            return bytes.Length;
        }
    }

    /// <summary>
    /// Copies an output into <paramref name="response"/> under <paramref name="name"/>, from its raw form when the server
    /// sent one, else from its typed contents; null when it did, else why not.
    /// </summary>
    public static string? Read(string name, TensorElementType type, long elements, ReadOnlySpan<byte> raw, bool hasRaw, InferTensorContents? contents, IServiceResponse response)
    {
        if (elements > Array.MaxLength)
        {
            return $"Output '{name}' has {elements} elements, more than a buffer holds.";
        }

        var count = (int)elements;
        return type switch
        {
            TensorElementType.Bool => hasRaw ? Bools(name, count, raw, response) : Copy(name, count, contents?.BoolContents, response),
            TensorElementType.Int32 => hasRaw ? Fixed<int>(name, count, raw, response) : Copy(name, count, contents?.IntContents, response),
            TensorElementType.Int64 => hasRaw ? Fixed<long>(name, count, raw, response) : Copy(name, count, contents?.Int64Contents, response),
            TensorElementType.Float32 => hasRaw ? Fixed<float>(name, count, raw, response) : Copy(name, count, contents?.Fp32Contents, response),
            TensorElementType.Float64 => hasRaw ? Fixed<double>(name, count, raw, response) : Copy(name, count, contents?.Fp64Contents, response),
            _ => hasRaw ? Strings(name, count, raw, response) : Strings(name, count, contents?.BytesContents, response),
        };
    }

    private static int? StringsLength(ReadOnlySpan<string> texts)
    {
        var length = 0;
        foreach (var text in texts)
        {
            try
            {
                length = checked(length + 4 + Utf8.GetByteCount(text));
            }
            catch (EncoderFallbackException)
            {
                return null;
            }
        }

        return length;
    }

    private static string? Fixed<T>(string name, int count, ReadOnlySpan<byte> raw, IServiceResponse response)
        where T : unmanaged
    {
        var size = Marshal.SizeOf<T>();
        if (raw.Length != (long)count * size)
        {
            return $"Output '{name}' has {raw.Length} bytes of raw contents, not the {count} × {size} its shape says.";
        }

        raw.CopyTo(MemoryMarshal.AsBytes(response.GetValues<T>(name, count).Span));
        return null;
    }

    private static string? Bools(string name, int count, ReadOnlySpan<byte> raw, IServiceResponse response)
    {
        if (raw.Length != count)
        {
            return $"Output '{name}' has {raw.Length} bytes of raw contents, not the {count} its shape says.";
        }

        var destination = response.GetValues<bool>(name, count).Span;
        for (var i = 0; i < count; i++)
        {
            destination[i] = raw[i] != 0;
        }

        return null;
    }

    private static string? Strings(string name, int count, ReadOnlySpan<byte> raw, IServiceResponse response)
    {
        if (count > raw.Length / 4)
        {
            return $"Output '{name}' has {raw.Length} bytes of raw contents, too few for its {count} elements: a BYTES element is at least its 4-byte length.";
        }

        var destination = response.GetValues<string>(name, count).Span;
        var at = 0;
        for (var i = 0; i < count; i++)
        {
            if (raw.Length - at < 4 || BinaryPrimitives.ReadInt32LittleEndian(raw[at..]) is var length && (length < 0 || length > raw.Length - at - 4))
            {
                return $"Output '{name}' ends within element {i} of its raw contents: a BYTES element is its length as 4 little-endian bytes, then its bytes.";
            }

            if (Text(raw.Slice(at + 4, length)) is not { } text)
            {
                return NotUtf8(name, i);
            }

            destination[i] = text;
            at += 4 + length;
        }

        return at == raw.Length ? null : $"Output '{name}' has {raw.Length - at} bytes of raw contents past its {count} elements.";
    }

    private static string? Strings(string name, int count, Google.Protobuf.Collections.RepeatedField<ByteString>? contents, IServiceResponse response)
    {
        if ((contents?.Count ?? 0) != count)
        {
            return Mismatch(name, contents?.Count ?? 0, count);
        }

        var destination = response.GetValues<string>(name, count).Span;
        for (var i = 0; i < count; i++)
        {
            if (Text(contents![i].Span) is not { } text)
            {
                return NotUtf8(name, i);
            }

            destination[i] = text;
        }

        return null;
    }

    private static string? Copy<T>(string name, int count, Google.Protobuf.Collections.RepeatedField<T>? contents, IServiceResponse response)
    {
        if ((contents?.Count ?? 0) != count)
        {
            return Mismatch(name, contents?.Count ?? 0, count);
        }

        var destination = response.GetValues<T>(name, count).Span;
        for (var i = 0; i < count; i++)
        {
            destination[i] = contents![i];
        }

        return null;
    }

    private static string? Text(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return Utf8.GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string NotUtf8(string name, int element) => $"Output '{name}' element {element} is not UTF-8: kserve_v2@1 reads a BYTES output as text.";

    private static string Mismatch(string name, int got, int count) =>
        $"Output '{name}' has {got} element(s) in its contents, not the {count} its shape says (and no raw contents).";
}
