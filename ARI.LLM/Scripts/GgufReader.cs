using System.Buffers.Binary;
using System.Text;

namespace ARI.LLM;

/// <summary>
/// Reads a small subset of GGUF metadata needed for KV-cache size estimation:
/// block_count (n_layers), attention.head_count_kv (n_kv_heads), attention.key_length (head_dim).
/// Spec: https://github.com/ggerganov/ggml/blob/master/docs/gguf.md
/// </summary>
public static class GgufReader
{
    private const uint MAGIC_GGUF = 0x46554747; // "GGUF"

    public record KvArchParams(int NLayers, int NKvHeads, int HeadDim);

    public static KvArchParams? TryRead(string path)
    {
        try
        {
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryRead(fs);
        }
        catch { return null; }
    }

    /// <summary>Same as the path overload, over any stream positioned at the start of a GGUF header —
    /// lets the setup wizard size a model from just the first few MB fetched over HTTP.</summary>
    public static KvArchParams? TryRead(Stream fs)
    {
        try
        {
            using BinaryReader br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (br.ReadUInt32() != MAGIC_GGUF)
                return null;
            uint version = br.ReadUInt32(); // 1, 2, or 3
            if (version is < 1 or > 3)
                return null;

            long tensorCount  = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32();
            long metaKvCount  = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32();

            int? nLayers = null, nKvHeads = null, headDim = null;

            for (long i = 0; i < metaKvCount; i++)
            {
                string key   = ReadString(br);
                GgufValueType vtype = (GgufValueType)br.ReadUInt32();
                object value = ReadValue(br, vtype);

                // Keys look like "llama.block_count", "qwen2.attention.head_count_kv", etc.
                string bare = key.Contains('.') ? key[(key.IndexOf('.') + 1)..] : key;

                if      (bare == "block_count")              nLayers  = ToInt(value);
                else if (bare == "attention.head_count_kv")  nKvHeads = ToInt(value);
                else if (bare is "attention.key_length" or "rope.dimension_count")
                    headDim = ToInt(value);

                if (nLayers.HasValue && nKvHeads.HasValue && headDim.HasValue)
                    return new(nLayers.Value, nKvHeads.Value, headDim.Value);
            }
        }
        catch { /* corrupt / truncated file */ }

        return null;
    }

    /// <summary>True when the model has a built-in multi-token-prediction head: its header carries
    /// <c>&lt;arch&gt;.nextn_predict_layers</c> greater than zero (the extra layer's tensors are named <c>blk.N.nextn.*</c>).
    /// The architecture keys are written before the tokenizer's, so the scan stops at the first tokenizer key rather
    /// than reading the whole vocabulary.</summary>
    public static bool HasMtpHead(string path)
    {
        try
        {
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return HasMtpHead(fs);
        }
        catch { return false; }
    }

    public static bool HasMtpHead(Stream fs)
    {
        try
        {
            using BinaryReader br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (br.ReadUInt32() != MAGIC_GGUF)
                return false;
            uint version = br.ReadUInt32();
            if (version is < 1 or > 3)
                return false;

            _ = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32(); // tensor count
            long metaKvCount = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32();

            for (long i = 0; i < metaKvCount; i++)
            {
                string key = ReadString(br);
                if (key.StartsWith("tokenizer.", StringComparison.Ordinal))
                    return false;
                GgufValueType vtype = (GgufValueType)br.ReadUInt32();
                object value = ReadValue(br, vtype);

                if (key.EndsWith(".nextn_predict_layers", StringComparison.Ordinal))
                    return (ToInt(value) ?? 0) > 0;
            }
        }
        catch { /* corrupt / truncated file */ }

        return false;
    }

    /// <summary>Reads the embedded <c>tokenizer.chat_template</c> string, or null if absent/unreadable.
    /// Used to detect features the template branches on (e.g. reasoning_effort).</summary>
    public static string? TryReadChatTemplate(string path)
    {
        try
        {
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using BinaryReader br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (br.ReadUInt32() != MAGIC_GGUF)
                return null;
            uint version = br.ReadUInt32();
            if (version is < 1 or > 3)
                return null;

            _ = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32(); // tensor count
            long metaKvCount = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32();

            for (long i = 0; i < metaKvCount; i++)
            {
                string key   = ReadString(br);
                GgufValueType vtype = (GgufValueType)br.ReadUInt32();
                object value = ReadValue(br, vtype);

                string bare = key.Contains('.') ? key[(key.IndexOf('.') + 1)..] : key;
                if (bare == "chat_template" && value is string tmpl)
                    return tmpl;
            }
        }
        catch { /* corrupt / truncated file */ }

        return null;
    }

    /// <summary>True when the model's chat template branches on <c>reasoning_effort</c> — the honest,
    /// offline signal that the model accepts the reasoning_effort request field. A custom template file
    /// (when the model overrides the built-in one) is checked in preference to the embedded template.</summary>
    public static bool SupportsReasoningEffort(string ggufPath, string? customTemplatePath = null)
    {
        try
        {
            if (customTemplatePath is { Length: > 0 } && File.Exists(customTemplatePath))
                return File.ReadAllText(customTemplatePath).Contains("reasoning_effort", StringComparison.Ordinal);
        }
        catch { /* fall back to embedded template */ }

        return TryReadChatTemplate(ggufPath)?.Contains("reasoning_effort", StringComparison.Ordinal) ?? false;
    }

    /// ##########################
    ///     private helpers
    /// ##########################
    private enum GgufValueType : uint
    {
        Uint8 = 0, Int8 = 1, Uint16 = 2, Int16 = 3,
        Uint32 = 4, Int32 = 5, Float32 = 6, Bool = 7,
        String = 8, Array = 9, Uint64 = 10, Int64 = 11, Float64 = 12,
    }

    private static string ReadString(BinaryReader br)
    {
        long len  = (long)br.ReadUInt64();
        byte[] bytes = br.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static object ReadValue(BinaryReader br, GgufValueType vtype) => vtype switch
    {
        GgufValueType.Uint8   => br.ReadByte(),
        GgufValueType.Int8    => br.ReadSByte(),
        GgufValueType.Uint16  => br.ReadUInt16(),
        GgufValueType.Int16   => br.ReadInt16(),
        GgufValueType.Uint32  => br.ReadUInt32(),
        GgufValueType.Int32   => br.ReadInt32(),
        GgufValueType.Float32 => br.ReadSingle(),
        GgufValueType.Bool    => br.ReadByte(),
        GgufValueType.String  => ReadString(br),
        GgufValueType.Uint64  => br.ReadUInt64(),
        GgufValueType.Int64   => br.ReadInt64(),
        GgufValueType.Float64 => br.ReadDouble(),
        GgufValueType.Array   => SkipArray(br),
        _                     => throw new InvalidDataException($"Unknown GGUF type {vtype}"),
    };

    private static object SkipArray(BinaryReader br)
    {
        GgufValueType elemType  = (GgufValueType)br.ReadUInt32();
        long count     = (long)br.ReadUInt64();
        for (long i = 0; i < count; i++) ReadValue(br, elemType);
        return 0;
    }

    private static int? ToInt(object v) => v switch
    {
        byte b    => b,
        sbyte sb  => sb,
        ushort us => us,
        short s   => s,
        uint ui   => (int)ui,
        int i     => i,
        ulong ul  => (int)ul,
        long l    => (int)l,
        _         => null,
    };
    /// ##########################
}
