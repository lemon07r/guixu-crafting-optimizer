using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xgame.Infrastructure.Content;

namespace CraftingOptimizerBench;

internal sealed class PckContentFileSystem : IContentFileSystem, IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryReader _reader;
    private readonly Dictionary<string, (long Offset, long Size)> _entries = new(StringComparer.Ordinal);
    private readonly long _fileBase;
    private readonly uint _flags;

    public PckContentFileSystem(string pckPath)
    {
        _stream = File.OpenRead(pckPath);
        _reader = new BinaryReader(_stream, Encoding.UTF8, leaveOpen: true);

        var magic = _reader.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != 'G' || magic[1] != 'D' || magic[2] != 'P' || magic[3] != 'C')
        {
            throw new InvalidDataException("Not a Godot PCK file: " + pckPath);
        }

        uint ver = _reader.ReadUInt32();
        _reader.ReadUInt32();
        _reader.ReadUInt32();
        _reader.ReadUInt32();

        if (ver == 2)
        {
            _flags = _reader.ReadUInt32();
            _fileBase = _reader.ReadInt64();
            _stream.Seek(16 * 4, SeekOrigin.Current);
        }
        else if (ver >= 3)
        {
            _flags = _reader.ReadUInt32();
            _fileBase = _reader.ReadInt64();
            long dirOffset = _reader.ReadInt64();
            _stream.Seek(dirOffset, SeekOrigin.Begin);
        }
        else
        {
            throw new NotSupportedException($"Unsupported PCK version: {ver}");
        }

        uint fileCount = _reader.ReadUInt32();
        for (uint i = 0; i < fileCount; i++)
        {
            int plen = _reader.ReadInt32();
            byte[] pbytes = _reader.ReadBytes(plen);
            string fpath = Encoding.UTF8.GetString(pbytes).TrimEnd('\0');
            long offset = _reader.ReadInt64();
            long size = _reader.ReadInt64();
            _stream.Seek(16 + 4, SeekOrigin.Current);
            _entries[fpath] = (offset, size);
        }
    }

    private static string Norm(string path) => path.Replace('\\', '/').TrimStart('/');

    public bool FileExists(string path) => _entries.ContainsKey(Norm(path));

    public bool DirectoryExists(string path)
    {
        string prefix = Norm(path).TrimEnd('/') + "/";
        foreach (string key in _entries.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public IEnumerable<string> EnumerateFiles(string directory, string pattern)
    {
        string prefix = Norm(directory).TrimEnd('/') + "/";
        foreach (string key in _entries.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string rest = key.Substring(prefix.Length);
            if (rest.Contains('/')) continue;
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, rest, ignoreCase: false))
            {
                yield return key;
            }
        }
    }

    public Stream OpenRead(string path)
    {
        string norm = Norm(path);
        if (!_entries.TryGetValue(norm, out var loc))
        {
            throw new FileNotFoundException("Entry not found in PCK: " + norm);
        }
        long realOff = (_flags & 2) != 0 ? _fileBase + loc.Offset : loc.Offset;
        _stream.Seek(realOff, SeekOrigin.Begin);
        byte[] data = _reader.ReadBytes((int)loc.Size);
        return new MemoryStream(data, writable: false);
    }

    public void Dispose()
    {
        _reader.Dispose();
        _stream.Dispose();
    }
}
