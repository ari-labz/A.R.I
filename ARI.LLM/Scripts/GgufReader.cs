using System.Buffers.Binary;
using System.Text;

namespace ARI.LLM;

public static class GgufReader
{
    // GGUF.
    private const uint MAGIC_GGUF = 0x46554747;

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

    public static KvArchParams? TryRead(Stream fs)
    {
        try
        {
            using BinaryReader br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (br.ReadUInt32() != MAGIC_GGUF)
                return null;
            // 1, 2 or 3.
            uint version = br.ReadUInt32();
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

                string bare = key.Contains('.') ? key[(key.IndexOf('.') + 1)..] : key;

                if      (bare == "block_count")
                    nLayers = ToInt(value);
                else if (bare == "attention.head_count_kv")
                    nKvHeads = ToInt(value);
                else if (bare is "attention.key_length" or "rope.dimension_count")
                    headDim = ToInt(value);

                if (nLayers.HasValue && nKvHeads.HasValue && headDim.HasValue)
                    return new(nLayers.Value, nKvHeads.Value, headDim.Value);
            }
        }
        catch { /* corrupt / truncated file */ }

        return null;
    }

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

            // Tensor count.
            _ = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32();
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

            // Tensor count.
            _ = version >= 2 ? (long)br.ReadUInt64() : br.ReadUInt32();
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
        for (long i = 0; i < count; i++)
            ReadValue(br, elemType);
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
