using System.IO;
using System.Text.Json;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Services;

/// <summary>
/// Manages saved BBS connections in a JSON phonebook file.
/// </summary>
public class PhonebookService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // Maps (Host, Port) to snapshot index for the 10 default BBSes
    private static readonly Dictionary<(string Host, int Port), int> DefaultSnapshotMap = new()
    {
        { ("absinthebbs.net", 1940), 0 },
        { ("telnet.deadmodemsociety.com", 1337), 1 },
        { ("20forbeers.com", 1337), 2 },
        { ("bbs.bottomlessabyss.net", 2023), 3 },
        { ("sbbs.dmine.net", 24), 4 },
        { ("bbs.erb.pw", 23), 5 },
        { ("dura-bbs.net", 6359), 6 },
        { ("wizardsrainbow.com", 23), 7 },
        { ("xibalba.l33t.codes", 44510), 8 },
        { ("d1st.org", 23), 9 },
    };

    private readonly string _filePath;
    private List<SavedConnection> _connections = [];

    public IReadOnlyList<SavedConnection> Connections => _connections;

    public PhonebookService()
    {
        _filePath = Path.Combine(AppSettings.GetAppDataDir(), "phonebook.json");
        Load();
        MigrateDefaultSnapshots();

        if (_connections.Count == 0)
            SeedDefaults();
    }

    public void Load()
    {
        if (!File.Exists(_filePath))
        {
            _connections = [];
            return;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            _connections = JsonSerializer.Deserialize<List<SavedConnection>>(json, JsonOptions) ?? [];
        }
        catch
        {
            _connections = [];
        }
    }

    private void SeedDefaults()
    {
        var defaults = new (string Name, string Host, int Port, int ScreenMode, string? Font)[]
        {
            ("aBSiNTHE BBS",          "absinthebbs.net",              1940, NativeBridge.SCREEN_MODE_80X50, "Topaz Plus (Amiga)"),
            ("Dead Modem Society",     "telnet.deadmodemsociety.com",  1337, NativeBridge.SCREEN_MODE_80X25, null),
            ("20 For Beers",           "20forbeers.com",               1337, NativeBridge.SCREEN_MODE_80X25, null),
            ("The Bottomless Abyss",   "bbs.bottomlessabyss.net",      2023, NativeBridge.SCREEN_MODE_80X25, null),
            ("Diamond Mine Online",    "sbbs.dmine.net",                 24, NativeBridge.SCREEN_MODE_80X25, null),
            ("The Quantum Wormhole",   "bbs.erb.pw",                     23, NativeBridge.SCREEN_MODE_80X25, null),
            ("Dura-Europos",           "dura-bbs.net",                 6359, NativeBridge.SCREEN_MODE_80X25, null),
            ("Wizard's Rainbow",       "wizardsrainbow.com",             23, NativeBridge.SCREEN_MODE_80X25, null),
            ("Xibalba",                "xibalba.l33t.codes",          44510, NativeBridge.SCREEN_MODE_80X25, null),
            ("Distortion",             "d1st.org",                       23, NativeBridge.SCREEN_MODE_80X25, null),
        };

        for (int i = 0; i < defaults.Length; i++)
        {
            var d = defaults[i];
            _connections.Add(new SavedConnection
            {
                Name = d.Name,
                Host = d.Host,
                Port = d.Port,
                ScreenMode = d.ScreenMode,
                FontName = d.Font,
                SortOrder = i,
                SnapshotPath = $"/Assets/snapshots/snapshot_{i}.png",
            });
        }

        Save();
    }

    private void MigrateDefaultSnapshots()
    {
        bool changed = false;
        foreach (var conn in _connections)
        {
            if (conn.SnapshotPath != null)
                continue;

            if (DefaultSnapshotMap.TryGetValue((conn.Host, conn.Port), out int index))
            {
                conn.SnapshotPath = $"/Assets/snapshots/snapshot_{index}.png";
                changed = true;
            }
        }

        if (changed)
            Save();
    }

    public void Save()
    {
        var json = JsonSerializer.Serialize(_connections, JsonOptions);
        var dir = Path.GetDirectoryName(_filePath);
        if (dir != null) Directory.CreateDirectory(dir);
        File.WriteAllText(_filePath, json);
    }

    public void Add(SavedConnection connection)
    {
        connection.SortOrder = _connections.Count;
        _connections.Add(connection);
        Save();
    }

    public void Update(SavedConnection connection)
    {
        var index = _connections.FindIndex(c => c.Id == connection.Id);
        if (index >= 0)
        {
            _connections[index] = connection;
            Save();
        }
    }

    public void Remove(string id)
    {
        _connections.RemoveAll(c => c.Id == id);
        Save();
    }

    public void MoveTo(string id, int newIndex)
    {
        var index = _connections.FindIndex(c => c.Id == id);
        if (index < 0 || index == newIndex) return;
        newIndex = Math.Clamp(newIndex, 0, _connections.Count - 1);
        var item = _connections[index];
        _connections.RemoveAt(index);
        _connections.Insert(newIndex, item);
        Save();
    }

    public void MoveUp(string id)
    {
        var index = _connections.FindIndex(c => c.Id == id);
        if (index > 0)
        {
            (_connections[index], _connections[index - 1]) =
                (_connections[index - 1], _connections[index]);
            Save();
        }
    }

    public void MoveDown(string id)
    {
        var index = _connections.FindIndex(c => c.Id == id);
        if (index >= 0 && index < _connections.Count - 1)
        {
            (_connections[index], _connections[index + 1]) =
                (_connections[index + 1], _connections[index]);
            Save();
        }
    }

    public SavedConnection? GetById(string id) =>
        _connections.FirstOrDefault(c => c.Id == id);
}
