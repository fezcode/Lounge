using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lounge.Core.Launch;

public enum TileKind
{
    /// <summary>An executable or shortcut; Target is the path, Args its arguments.</summary>
    App,
    /// <summary>A URL or protocol handed to the shell (steam://open/bigpicture).</summary>
    Protocol,
    /// <summary>A Microsoft Store app; Target is its AppUserModelID.</summary>
    StoreApp,
    /// <summary>Cogas, opened straight into Big Picture.</summary>
    Cogas,
    /// <summary>A web page in the embedded browser; Target is the URL.</summary>
    Web,
    /// <summary>Something built into Lounge; Target names it ("starfall", "browser").</summary>
    Builtin,
}

public enum ReturnBehaviour { Default, Switch, Close, Ask }

public sealed class Tile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public TileKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public string Args { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    /// <summary>An image path; empty uses the app's own icon or a generated monogram.</summary>
    public string Icon { get; set; } = "";
    /// <summary>Brand colour used for the monogram and tile glow.</summary>
    public string Color { get; set; } = "#3A3A4A";
    /// <summary>A wordmark bundled in Assets/Logos ("prime"), shown wide on the tile.</summary>
    public string Logo { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public bool AllowMouse { get; set; }
    /// <summary>A website's own page zoom (1.25 = 125%); 0 uses the Page zoom setting.</summary>
    public double Zoom { get; set; }
    public bool OpenExternally { get; set; }
    public bool IsGame { get; set; }
    public ReturnBehaviour OnReturn { get; set; } = ReturnBehaviour.Default;
    public bool Hidden { get; set; }
    public bool Pinned { get; set; }

    public bool IsWeb => Kind == TileKind.Web;
    /// <summary>Lounge's own browser (an address or a search, optionally private).</summary>
    public bool IsBrowser => Kind == TileKind.Builtin && Target == "browser";
    /// <summary>Shown with the websites: web tiles and the browser.</summary>
    public bool InWebRow => IsWeb || IsBrowser;

    public Tile Clone() => (Tile)MemberwiseClone();
}

/// <summary>Home tiles: apps, games, web pages. Order is the list order and the user
/// moves tiles with the controller (hold A).</summary>
public sealed class TileStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly List<Tile> _tiles;

    public event Action? Changed;
    public string? LoadNotice { get; private set; }
    public bool Persist { get; set; } = true;

    public TileStore(string path)
    {
        _path = path;
        _tiles = Load(out var migrated);
        if (migrated) Save();
    }

    /// <summary>One-time changes to saved tiles, recorded beside tiles.json so each runs
    /// once and a later choice by the user (removing a tile, switching it back) sticks.</summary>
    private static readonly string[] Migrations = ["logos", "prime-inside", "hbomax", "starfall", "hellgate-gone", "browser", "bells-and-lamps-gone", "spotify-gone", "appletv", "tv-agent-tizen9"];

    private string MigrationsPath => Path.ChangeExtension(_path, ".migrations");

    private HashSet<string> ReadMigrations()
    {
        try { return File.Exists(MigrationsPath) ? File.ReadAllLines(MigrationsPath).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet() : []; }
        catch (IOException) { return []; }
    }

    private void WriteMigrations(IEnumerable<string> done)
    {
        if (Persist) AtomicFile.WriteAllText(MigrationsPath, string.Join(Environment.NewLine, done) + Environment.NewLine);
    }

    public static TileStore InMemory() => new(Path.Combine(Path.GetTempPath(), "lounge-tiles-" + Guid.NewGuid().ToString("N") + ".json")) { Persist = false };

    public IReadOnlyList<Tile> All => _tiles;
    /// <summary>Pinned tiles come first, then the rest in the user's order.</summary>
    public IEnumerable<Tile> Web => _tiles.Where(t => t.InWebRow && !t.Hidden).OrderByDescending(t => t.Pinned);
    public IEnumerable<Tile> Apps => _tiles.Where(t => !t.InWebRow && !t.Hidden).OrderByDescending(t => t.Pinned);

    public void SetPinned(string id, bool pinned)
    {
        if (Find(id) is { } t) { t.Pinned = pinned; Save(); }
    }
    public IEnumerable<Tile> HiddenTiles => _tiles.Where(t => t.Hidden);

    private List<Tile> Load(out bool migrated)
    {
        migrated = false;
        if (!File.Exists(_path)) return FreshDefaults();
        try
        {
            var tiles = JsonSerializer.Deserialize<List<Tile>>(File.ReadAllText(_path), Json) ?? Defaults();
            var done = ReadMigrations();
            var before = done.Count;
            // Wordmarks bundled since 1.0.10 for the default streaming tiles. Once only: the
            // editor can now set a tile back to its site icon.
            if (done.Add("logos"))
                foreach (var t in tiles.Where(t => t.Logo.Length == 0))
                    t.Logo = Defaults().FirstOrDefault(d => d.Id == t.Id && d.Target == t.Target)?.Logo ?? "";
            // 1.0.25: Cogas and Steam get their own icons instead of letters. Only tiles
            // still without a logo, so a picture chosen in the editor stays.
            if (done.Add("game-logos"))
                foreach (var t in tiles.Where(t => t.Logo.Length == 0 && string.IsNullOrEmpty(t.Icon)))
                    if (Defaults().FirstOrDefault(d => d.Id == t.Id && d.Kind == t.Kind && d.Target == t.Target && d.Id is "cogas" or "steam") is { } d)
                        t.Logo = d.Logo;
            // 1.0.16: Prime Video plays inside Lounge now. 1.0.9 to 1.0.15 forced it into Edge.
            if (done.Add("prime-inside"))
                foreach (var t in tiles.Where(t => t.IsWeb && t.Target.Contains("primevideo.com", StringComparison.OrdinalIgnoreCase)))
                    t.OpenExternally = false;
            // 1.0.16: HBO Max joins the default tiles, beside Prime Video.
            if (done.Add("hbomax") && !tiles.Any(t => t.Id == "hbomax" || t.Target.Contains("hbomax.com", StringComparison.OrdinalIgnoreCase)))
            {
                var prime = tiles.FindIndex(t => t.Id == "prime");
                var at = prime >= 0 ? prime + 1 : tiles.FindLastIndex(t => t.IsWeb) + 1;
                tiles.Insert(at > 0 ? at : tiles.Count, Defaults().Single(d => d.Id == "hbomax"));
            }
            // 1.0.20: Starfall, Lounge's own shooter, joins the games beside Steam.
            if (done.Add("starfall") && !tiles.Any(t => t.Id == "starfall"))
            {
                var steam = tiles.FindIndex(t => t.Id == "steam");
                tiles.Insert(steam >= 0 ? steam + 1 : Math.Min(2, tiles.Count), Defaults().Single(d => d.Id == "starfall"));
            }
            // 1.0.21: Hellgate (1.0.20's Doom-style game) is gone; so is its tile.
            if (done.Add("hellgate-gone")) tiles.RemoveAll(t => t.Kind == TileKind.Builtin && t.Target == "hellgate");
            // 1.0.22: Lounge's browser (with private browsing) joins the end of the websites.
            if (done.Add("browser") && !tiles.Any(t => t.IsBrowser))
                tiles.Insert(tiles.FindLastIndex(t => t.IsWeb) + 1, Defaults().Single(d => d.Id == "browser"));
            // Bellringer, Lamplighter and a Spotify tile were tried in a development build and
            // dropped; their tiles go if that build added them.
            if (done.Add("bells-and-lamps-gone"))
                tiles.RemoveAll(t => t.Kind == TileKind.Builtin && t.Target is "bellringer" or "lamplighter");
            if (done.Add("spotify-gone")) tiles.RemoveAll(t => t.Id == "spotify" && t.Kind == TileKind.Web);
            // 1.0.33: Apple TV joins the streaming tiles, after HBO Max (or Prime Video).
            if (done.Add("appletv") && !tiles.Any(t => t.Id == "appletv" || t.Target.Contains("tv.apple.com", StringComparison.OrdinalIgnoreCase)))
            {
                var after = tiles.FindIndex(t => t.Id == "hbomax");
                if (after < 0) after = tiles.FindIndex(t => t.Id == "prime");
                var at = after >= 0 ? after + 1 : tiles.FindLastIndex(t => t.IsWeb && !t.IsBrowser) + 1;
                tiles.Insert(at > 0 ? at : tiles.Count, Defaults().Single(d => d.Id == "appletv"));
            }
            // YouTube warned "This device no longer fully supports YouTube" while Lounge claimed
            // to be a 2021 TV (Tizen 6.0). Tiles store the identity, so move the saved ones too.
            if (done.Add("tv-agent-tizen9"))
                foreach (var t in tiles.Where(t => t.UserAgent == RetiredTvUserAgent)) t.UserAgent = TvUserAgent;
            if (done.Count != before) { WriteMigrations(done); migrated = true; }
            return tiles;
        }
        catch (JsonException)
        {
            var moved = AtomicFile.SetAside(_path);
            LoadNotice = "Your home tiles could not be read, so the defaults are back." +
                         (moved is null ? "" : $" The old file was kept as {Path.GetFileName(moved)}.");
            return FreshDefaults();
        }
    }

    /// <summary>The defaults already include every migration's result.</summary>
    private List<Tile> FreshDefaults()
    {
        WriteMigrations(Migrations);
        return Defaults();
    }

    /// <summary>The wordmark bundled in Assets/Logos for a streaming site's address, if any.</summary>
    public static string? LogoFor(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var host = u.Host.ToLowerInvariant();
        bool Is(string domain) => host == domain || host.EndsWith("." + domain);
        return Is("primevideo.com") ? "prime" : Is("netflix.com") ? "netflix" : Is("hbomax.com") ? "hbomax" : Is("tv.apple.com") ? "appletv" : null;
    }

    /// <summary>A 2025 Samsung TV (Tizen 9). When YouTube starts calling it too old, move it
    /// to a newer one and add a migration for the tiles that saved this one.</summary>
    public const string TvUserAgent =
        "Mozilla/5.0 (SMART-TV; LINUX; Tizen 9.0) AppleWebKit/537.36 (KHTML, like Gecko) 120.0.6099.5/9.0 TV Safari/537.36";
    private const string RetiredTvUserAgent =
        "Mozilla/5.0 (SMART-TV; Linux; Tizen 6.0) AppleWebKit/537.36 (KHTML, like Gecko) 76.0.3809.146/6.0 TV Safari/537.36";

    public static List<Tile> Defaults() =>
    [
        new() { Id = "cogas", Kind = TileKind.Cogas, Name = "Cogas", Color = "#6C4BFF", IsGame = true, Logo = "cogas" },
        new() { Id = "steam", Kind = TileKind.Protocol, Name = "Steam Big Picture", Target = "steam://open/bigpicture", Color = "#1B2838", IsGame = true, Logo = "steam" },
        new() { Id = "starfall", Kind = TileKind.Builtin, Name = "Starfall", Target = "starfall", Color = "#7A1FA2", IsGame = true, Logo = "starfall" },
        new() { Id = "youtube", Kind = TileKind.Web, Name = "YouTube", Target = "https://www.youtube.com/tv", UserAgent = TvUserAgent, Color = "#FF0033" },
        new() { Id = "netflix", Kind = TileKind.Web, Name = "Netflix", Target = "https://www.netflix.com/browse", Color = "#E50914", AllowMouse = true, Logo = "netflix" },
        new() { Id = "disney", Kind = TileKind.Web, Name = "Disney+", Target = "https://www.disneyplus.com/", Color = "#113CCF", AllowMouse = true },
        new() { Id = "prime", Kind = TileKind.Web, Name = "Prime Video", Target = "https://www.primevideo.com/", Color = "#1A98FF", AllowMouse = true, Logo = "prime" },
        new() { Id = "hbomax", Kind = TileKind.Web, Name = "HBO Max", Target = "https://play.hbomax.com/", Color = "#0047FF", AllowMouse = true, Logo = "hbomax" },
        new() { Id = "appletv", Kind = TileKind.Web, Name = "Apple TV", Target = "https://tv.apple.com/", Color = "#1D1D1F", AllowMouse = true, Logo = "appletv" },
        new() { Id = "twitch", Kind = TileKind.Web, Name = "Twitch", Target = "https://www.twitch.tv/", Color = "#9146FF", AllowMouse = true },
        new() { Id = "browser", Kind = TileKind.Builtin, Name = "Browser", Target = "browser", Color = "#2F6FEB" },
    ];

    public Tile? Find(string id) => _tiles.FirstOrDefault(t => t.Id == id);

    public void Add(Tile t) { _tiles.Add(t); Save(); }

    public void Update(Tile t)
    {
        var i = _tiles.FindIndex(x => x.Id == t.Id);
        if (i < 0) _tiles.Add(t); else _tiles[i] = t;
        Save();
    }

    public void Remove(string id) { _tiles.RemoveAll(t => t.Id == id); Save(); }

    /// <summary>Moves a tile one place among the visible tiles of its group.</summary>
    public void Move(string id, int direction)
    {
        var tile = Find(id);
        if (tile is null) return;
        var group = _tiles.Where(t => t.InWebRow == tile.InWebRow && !t.Hidden && t.Pinned == tile.Pinned).ToList();
        var gi = group.IndexOf(tile);
        var target = gi + direction;
        if (target < 0 || target >= group.Count) return;
        var other = group[target];
        int a = _tiles.IndexOf(tile), b = _tiles.IndexOf(other);
        (_tiles[a], _tiles[b]) = (_tiles[b], _tiles[a]);
        Save();
    }

    public void SetHidden(string id, bool hidden)
    {
        if (Find(id) is { } t) { t.Hidden = hidden; Save(); }
    }

    public void ResetDefaults()
    {
        _tiles.Clear();
        _tiles.AddRange(Defaults());
        WriteMigrations(Migrations);
        Save();
    }

    private void Save()
    {
        if (Persist) AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_tiles, Json));
        Changed?.Invoke();
    }
}
