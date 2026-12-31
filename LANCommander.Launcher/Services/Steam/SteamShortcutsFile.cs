using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LANCommander.Launcher.Services.Steam;

/// <summary>
/// Reads and writes Steam's <c>shortcuts.vdf</c>, the binary KeyValues file holding a user's non-Steam
/// games. Everything read is written back as it was, including fields this class knows nothing about, so
/// the user's other shortcuts are never altered.
/// </summary>
public sealed class SteamShortcutsFile
{
    private const string RootName = "shortcuts";

    private readonly Node _document;

    private SteamShortcutsFile(Node document) => _document = document;

    /// <summary>The user's shortcuts, in Steam's order.</summary>
    public IEnumerable<SteamShortcut> Shortcuts =>
        Root.Children.Where(c => c.Type == NodeType.Map).Select(c => new SteamShortcut(c));

    private Node Root => _document.Children.First(c => c.IsNamed(RootName));

    public static SteamShortcutsFile Create()
    {
        var document = new Node(NodeType.Map, string.Empty);

        document.Children.Add(new Node(NodeType.Map, RootName));

        return new SteamShortcutsFile(document);
    }

    /// <summary>Reads the file, or starts an empty one when the user has no shortcuts yet.</summary>
    /// <exception cref="InvalidDataException">The file isn't one this class can write back safely.</exception>
    public static SteamShortcutsFile Load(string path)
        => File.Exists(path) && File.ReadAllBytes(path) is { Length: > 0 } bytes ? Parse(bytes) : Create();

    public static SteamShortcutsFile Parse(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));

        var document = new Node(NodeType.Map, string.Empty);

        try
        {
            ReadChildren(reader, document);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Steam's shortcuts file is incomplete.", ex);
        }

        if (!document.Children.Any(c => c.Type == NodeType.Map && c.IsNamed(RootName)))
            throw new InvalidDataException("Steam's shortcuts file has no list of shortcuts.");

        return new SteamShortcutsFile(document);
    }

    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        WriteChildren(writer, _document);
        writer.Flush();

        return stream.ToArray();
    }

    /// <summary>
    /// Replaces the file in one step, keeping what was there before as <c>shortcuts.vdf.lancommander.bak</c>.
    /// </summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var temporary = path + ".lancommander.tmp";

        File.WriteAllBytes(temporary, ToBytes());

        if (File.Exists(path))
            File.Copy(path, path + ".lancommander.bak", overwrite: true);

        File.Move(temporary, path, overwrite: true);
    }

    public SteamShortcut Add()
    {
        // Entries are keyed by position, but a gap may have been left by another tool
        var next = Root.Children
            .Select(c => int.TryParse(c.Name, out var index) ? index : -1)
            .DefaultIfEmpty(-1)
            .Max() + 1;

        var node = new Node(NodeType.Map, next.ToString());

        Root.Children.Add(node);

        return new SteamShortcut(node);
    }

    public void Remove(SteamShortcut shortcut)
    {
        Root.Children.Remove(shortcut.Node);

        // Entries are keyed by position, so close the gap
        for (var i = 0; i < Root.Children.Count; i++)
            Root.Children[i].Name = i.ToString();
    }

    private static void ReadChildren(BinaryReader reader, Node parent)
    {
        while (true)
        {
            var type = (NodeType)reader.ReadByte();

            if (type == NodeType.End)
                return;

            var node = new Node(type, Encoding.UTF8.GetString(ReadString(reader)));

            switch (type)
            {
                case NodeType.Map:
                    ReadChildren(reader, node);
                    break;
                case NodeType.String:
                    node.Value = ReadString(reader);
                    break;
                case NodeType.Int32:
                case NodeType.Float:
                case NodeType.Pointer:
                case NodeType.Color:
                    node.Value = ReadExactly(reader, 4);
                    break;
                case NodeType.UInt64:
                case NodeType.Int64:
                    node.Value = ReadExactly(reader, 8);
                    break;
                default:
                    throw new InvalidDataException($"Steam's shortcuts file has a field of unknown type {(byte)type}.");
            }

            parent.Children.Add(node);
        }
    }

    private static byte[] ReadExactly(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(count);

        return bytes.Length == count ? bytes : throw new EndOfStreamException();
    }

    private static byte[] ReadString(BinaryReader reader)
    {
        var bytes = new List<byte>();

        while (reader.ReadByte() is var b && b != 0)
            bytes.Add(b);

        return bytes.ToArray();
    }

    private static void WriteChildren(BinaryWriter writer, Node parent)
    {
        foreach (var node in parent.Children)
        {
            writer.Write((byte)node.Type);
            writer.Write(Encoding.UTF8.GetBytes(node.Name));
            writer.Write((byte)0);

            if (node.Type == NodeType.Map)
            {
                WriteChildren(writer, node);
                continue;
            }

            writer.Write(node.Value);

            if (node.Type == NodeType.String)
                writer.Write((byte)0);
        }

        writer.Write((byte)NodeType.End);
    }

    internal enum NodeType : byte
    {
        Map = 0,
        String = 1,
        Int32 = 2,
        Float = 3,
        Pointer = 4,
        Color = 6,
        UInt64 = 7,
        End = 8,
        Int64 = 10,
    }

    /// <summary>One field. Values stay as the bytes they were read as, so they can't change on the way through.</summary>
    internal sealed class Node(NodeType type, string name)
    {
        public NodeType Type { get; } = type;
        public string Name { get; set; } = name;
        public byte[] Value { get; set; } = [];
        public List<Node> Children { get; } = [];

        // Steam has written the same field with different casing over the years ("AppName", "appname")
        public bool IsNamed(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>One non-Steam game in <see cref="SteamShortcutsFile"/>.</summary>
public sealed class SteamShortcut
{
    private readonly SteamShortcutsFile.Node _node;

    internal SteamShortcut(SteamShortcutsFile.Node node) => _node = node;

    internal SteamShortcutsFile.Node Node => _node;

    /// <summary>The id Steam names the shortcut's artwork files after.</summary>
    public uint AppId
    {
        get => (uint)GetInt("appid");
        set => SetInt("appid", (int)value);
    }

    public string Name { get => GetString("AppName"); set => SetString("AppName", value); }
    public string Executable { get => GetString("Exe"); set => SetString("Exe", value); }
    public string StartDirectory { get => GetString("StartDir"); set => SetString("StartDir", value); }
    public string Icon { get => GetString("icon"); set => SetString("icon", value); }
    public string LaunchOptions { get => GetString("LaunchOptions"); set => SetString("LaunchOptions", value); }

    public IReadOnlyList<string> Tags
    {
        get => Find("tags", SteamShortcutsFile.NodeType.Map)?.Children
            .Where(c => c.Type == SteamShortcutsFile.NodeType.String)
            .Select(c => Encoding.UTF8.GetString(c.Value))
            .ToList() ?? [];
        set
        {
            var tags = FindOrAdd("tags", SteamShortcutsFile.NodeType.Map);

            tags.Children.Clear();

            for (var i = 0; i < value.Count; i++)
                tags.Children.Add(new(SteamShortcutsFile.NodeType.String, i.ToString()) { Value = Encoding.UTF8.GetBytes(value[i]) });
        }
    }

    public int GetInt(string name)
        => Find(name, SteamShortcutsFile.NodeType.Int32) is { } node ? BitConverter.ToInt32(node.Value) : 0;

    public void SetInt(string name, int value)
        => FindOrAdd(name, SteamShortcutsFile.NodeType.Int32).Value = BitConverter.GetBytes(value);

    public string GetString(string name)
        => Find(name, SteamShortcutsFile.NodeType.String) is { } node ? Encoding.UTF8.GetString(node.Value) : string.Empty;

    public void SetString(string name, string value)
        // Strings end at the first null, so one inside a value would corrupt everything after it
        => FindOrAdd(name, SteamShortcutsFile.NodeType.String).Value = Encoding.UTF8.GetBytes(value.Replace("\0", string.Empty));

    private SteamShortcutsFile.Node? Find(string name, SteamShortcutsFile.NodeType type)
        => _node.Children.FirstOrDefault(c => c.Type == type && c.IsNamed(name));

    private SteamShortcutsFile.Node FindOrAdd(string name, SteamShortcutsFile.NodeType type)
    {
        if (Find(name, type) is { } existing)
            return existing;

        var node = new SteamShortcutsFile.Node(type, name);

        _node.Children.Add(node);

        return node;
    }
}
