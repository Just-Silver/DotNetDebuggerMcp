using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace DotNetDebuggerMcp.Services;

internal static class SingleFileRuntimeConfig
{
    private const int MaxHostBytes = 32 * 1024 * 1024;
    private const int MaxConfigBytes = 1024 * 1024;
    private const int MaxDepsBytes = 8 * 1024 * 1024;

    // HostWriter places a little-endian manifest offset immediately before this apphost signature.
    private static ReadOnlySpan<byte> Signature =>
    [
        0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
        0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
    ];

    internal static byte[]? TryRead(string appHostPath)
        => TryReadManifestEntry(appHostPath, isDependencies: false);

    internal static byte[]? TryReadDependencies(string appHostPath)
        => TryReadManifestEntry(appHostPath, isDependencies: true);

    private static byte[]? TryReadManifestEntry(string appHostPath, bool isDependencies)
    {
        try
        {
            using var stream = File.OpenRead(appHostPath);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (pe.PEHeaders.PEHeader is null || pe.HasMetadata) return null;
            var hostBytes = Math.Max(pe.PEHeaders.PEHeader.SizeOfHeaders,
                pe.PEHeaders.SectionHeaders.Select(section => (long)section.PointerToRawData + section.SizeOfRawData).DefaultIfEmpty(0).Max());
            if (hostBytes <= 0 || hostBytes > MaxHostBytes || hostBytes > stream.Length) return null;

            stream.Position = 0;
            var host = new byte[(int)hostBytes];
            stream.ReadExactly(host);
            var signature = host.AsSpan().IndexOf(Signature);
            if (signature < sizeof(long)) return null;
            var manifest = BinaryPrimitives.ReadInt64LittleEndian(host.AsSpan(signature - sizeof(long)));
            return manifest < hostBytes || manifest > stream.Length - 54 ? null : ReadEntry(stream, manifest, hostBytes, isDependencies);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[]? ReadEntry(Stream stream, long manifest, long hostBytes, bool isDependencies)
    {
        stream.Position = manifest;
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 6 || reader.ReadUInt32() != 0 || reader.ReadInt32() <= 0) return null;

        // This SDK format uses a short UTF-8 bundle ID. Reject alternate or unbounded encodings.
        var idLength = reader.ReadByte();
        if (idLength is 0 or > 64 || stream.Length - stream.Position < idLength + 40) return null;
        stream.Position += idLength + (isDependencies ? 0 : 16);
        var offset = reader.ReadInt64();
        var size = reader.ReadInt64();
        if (offset < hostBytes || offset >= manifest || size <= 0
            || size > (isDependencies ? MaxDepsBytes : MaxConfigBytes) || size > manifest - offset)
            return null;

        stream.Position = offset;
        var result = new byte[(int)size];
        stream.ReadExactly(result);
        return result;
    }
}
