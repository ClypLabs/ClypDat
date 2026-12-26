using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;

namespace ClypDat.App.Services;

public enum SteamAppKind { Unknown, Game, NonGame }

// Format: https://github.com/ValveResourceFormat/SteamAppInfo/blob/master/README.md
// Parse a private, bounded copy. Never publish a partly read classification table.
internal static class SteamAppInfoReader
{
    private const uint ShardMagic = 0x0756442A;
    private const int ShardHeaderSize = 44;

    // Since November 2026 Steam splits appinfo.vdf into appinfo/appinfo_XX.vdf.
    // It deletes the single file once converted, so one that still exists is current.
    internal static IReadOnlyList<FileInfo> MetadataFiles(string steamPath)
    {
        var cache = Path.Combine(steamPath, "appcache");
        var single = new FileInfo(Path.Combine(cache, "appinfo.vdf"));
        if (single.Exists) return [single];
        var shards = new DirectoryInfo(Path.Combine(cache, "appinfo"));
        return shards.Exists ? shards.GetFiles("appinfo_*.vdf").OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToArray() : [];
    }

    // Steam rewrites shards independently while running, so one unreadable shard
    // must not discard the rest. Its apps keep their previous classification.
    internal static (FrozenDictionary<int, SteamAppKind> Kinds, bool Complete) ReadAll(
        IReadOnlyList<FileInfo> files, IReadOnlyDictionary<int, SteamAppKind> previous)
    {
        if (files.Count == 0) throw new FileNotFoundException("No Steam appinfo files were found.");
        if (files.Count == 1) return (Read(files[0].FullName), true);
        var read = new Dictionary<int, SteamAppKind>();
        Exception? failure = null;
        var failed = 0;
        foreach (var file in files)
        {
            try { foreach (var (id, kind) in Read(file.FullName)) read[id] = kind; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                failure = error;
                failed++;
            }
        }
        if (failure is null) return (read.ToFrozenDictionary(), true);
        if (failed == files.Count) throw new IOException($"No Steam appinfo shard could be read: {failure.Message}", failure);
        AppLog.Debug($"Steam classification skipped {failed} of {files.Count} shards: {failure.Message}");
        foreach (var (id, kind) in previous) read.TryAdd(id, kind);
        return (read.ToFrozenDictionary(), false);
    }

    internal static FrozenDictionary<int, SteamAppKind> Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 512 * 1024 * 1024) throw new InvalidDataException("Steam appinfo is too large.");
        var modified = File.GetLastWriteTimeUtc(path);
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        if (file.Length != bytes.Length || File.GetLastWriteTimeUtc(path) != modified)
            throw new IOException("Steam appinfo changed during reading.");
        return Parse(bytes);
    }

    internal static FrozenDictionary<int, SteamAppKind> Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
        var version = reader.ReadUInt32();
        if (version == ShardMagic) return ParseShard(bytes, reader);
        if (version is < 0x07564427 or > 0x07564429) throw new InvalidDataException("Unsupported Steam appinfo format.");
        reader.ReadUInt32(); // universe
        string[]? strings = null;
        long recordsEnd = stream.Length;
        if (version == 0x07564429)
        {
            recordsEnd = reader.ReadInt64();
            if (recordsEnd < stream.Position + 4 || recordsEnd > stream.Length - 4) throw new InvalidDataException("Invalid Steam string table offset.");
            var start = stream.Position;
            stream.Position = recordsEnd;
            var count = reader.ReadUInt32();
            if (count > 2_000_000 || count > stream.Length - stream.Position) throw new InvalidDataException("Invalid Steam string count.");
            strings = new string[count];
            for (var i = 0; i < strings.Length; i++) strings[i] = ReadString(reader);
            stream.Position = start;
        }

        var kinds = new Dictionary<int, SteamAppKind>();
        while (stream.Position <= recordsEnd - 4)
        {
            var appId = reader.ReadInt32();
            if (appId == 0) return kinds.ToFrozenDictionary();
            if (appId < 0 || stream.Position > recordsEnd - 4) throw new InvalidDataException("Invalid Steam app ID.");
            var size = reader.ReadUInt32();
            var headerSize = version >= 0x07564428 ? 60 : 40;
            if (size < headerSize || size > recordsEnd - stream.Position) throw new InvalidDataException("Truncated Steam app record.");
            var end = stream.Position + size;
            stream.Position += 40; // state, timestamp, token, text hash, change number
            var hash = version >= 0x07564428 ? reader.ReadBytes(20) : null;
            var data = reader.ReadBytes(checked((int)(end - stream.Position)));
            kinds[appId] = ParseRecord(data, hash, strings);
        }
        throw new InvalidDataException("Missing Steam appinfo footer.");
    }

    private static FrozenDictionary<int, SteamAppKind> ParseShard(byte[] bytes, BinaryReader reader)
    {
        var stream = reader.BaseStream;
        if (bytes.Length < ShardHeaderSize) throw new InvalidDataException("Truncated Steam appinfo shard.");
        stream.Position = 16; // magic, universe, shard index, shard count
        var appCount = reader.ReadUInt32();
        var indexSize = reader.ReadUInt32();
        var stringCount = reader.ReadUInt32();
        var stringSize = reader.ReadUInt32();
        var dataSize = reader.ReadUInt32();
        if ((long)ShardHeaderSize + indexSize + stringSize + dataSize != bytes.Length || stringCount > stringSize)
            throw new InvalidDataException("Invalid Steam appinfo shard size.");
        var stringStart = ShardHeaderSize + (long)indexSize;
        var dataStart = stringStart + stringSize;

        stream.Position = stringStart;
        var strings = new string[stringCount];
        for (var i = 0; i < strings.Length; i++) strings[i] = ReadString(reader);
        if (stream.Position != dataStart) throw new InvalidDataException("Invalid Steam string table size.");

        var kinds = new Dictionary<int, SteamAppKind>();
        stream.Position = ShardHeaderSize;
        for (var i = 0u; i < appCount; i++)
        {
            if (stream.Position > stringStart - 16) throw new InvalidDataException("Truncated Steam appinfo index.");
            var appId = reader.ReadInt32();
            var offset = reader.ReadUInt32();
            var size = reader.ReadUInt32();
            var summarySize = reader.ReadUInt32(); // variable: lists add-on app IDs
            if (appId <= 0) throw new InvalidDataException("Invalid Steam app ID.");
            if (summarySize > stringStart - stream.Position || size < 20 || (long)offset + size > dataSize)
                throw new InvalidDataException("Truncated Steam app record.");
            stream.Position += summarySize;
            var record = bytes.AsSpan((int)(dataStart + offset), (int)size);
            kinds[appId] = ParseRecord(record[20..].ToArray(), record[..20].ToArray(), strings);
        }
        if (stream.Position != stringStart) throw new InvalidDataException("Invalid Steam appinfo index size.");
        return kinds.ToFrozenDictionary();
    }

    private static SteamAppKind ParseRecord(byte[] data, byte[]? hash, string[]? strings)
    {
        if (hash is not null && !SHA1.HashData(data).AsSpan().SequenceEqual(hash))
            throw new InvalidDataException("Steam app record hash mismatch.");
        using var record = new BinaryReader(new MemoryStream(data, false), new UTF8Encoding(false, true));
        string? type = null;
        ReadObject(record, strings, "", 0, ref type);
        if (record.BaseStream.Position != data.Length) throw new InvalidDataException("Invalid Steam record ending.");
        return type?.ToLowerInvariant() switch
        {
            "game" or "demo" or "beta" => SteamAppKind.Game,
            null or "" => SteamAppKind.Unknown,
            _ => SteamAppKind.NonGame
        };
    }

    private static void ReadObject(BinaryReader reader, string[]? strings, string path, int depth, ref string? appType)
    {
        if (depth > 64) throw new InvalidDataException("Steam VDF nesting limit exceeded.");
        while (true)
        {
            var type = reader.ReadByte();
            if (type == 8) return;
            string key;
            if (strings is null) key = ReadString(reader);
            else
            {
                var index = reader.ReadUInt32();
                if (index >= strings.Length) throw new InvalidDataException("Invalid Steam string index.");
                key = strings[index];
            }
            var childPath = path.Length == 0 ? key : path + "/" + key;
            switch (type)
            {
                case 0: ReadObject(reader, strings, childPath, depth + 1, ref appType); break;
                case 1:
                    if (childPath.Equals("appinfo/common/type", StringComparison.OrdinalIgnoreCase))
                        appType = ReadString(reader);
                    else SkipString(reader);
                    break;
                case 2: case 3: case 4: case 6: reader.ReadUInt32(); break;
                case 7: case 10: reader.ReadUInt64(); break;
                default: throw new InvalidDataException("Unsupported Steam VDF value type.");
            }
        }
    }

    private static void SkipString(BinaryReader reader)
    {
        // Steam descriptions can contain non-UTF8 bytes. Only classification
        // values need decoding; still reject oversized or unterminated strings.
        var length = 0;
        while (reader.ReadByte() != 0)
            if (++length > 1024 * 1024) throw new InvalidDataException("Steam VDF string limit exceeded.");
    }

    private static string ReadString(BinaryReader reader)
    {
        using var bytes = new MemoryStream();
        byte value;
        while ((value = reader.ReadByte()) != 0)
        {
            if (bytes.Length >= 1024 * 1024) throw new InvalidDataException("Steam VDF string limit exceeded.");
            bytes.WriteByte(value);
        }
        return new UTF8Encoding(false, true).GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
    }
}
