using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using JetBrains.Annotations;

namespace AcTools.Platform {
    /// <summary>
    /// Finds where Steam, Assetto Corsa, its Proton prefix and the Proton build used for it live on Linux.
    /// Every value can be overridden with an environment variable:
    ///   ACTOOLS_STEAM_ROOT   Steam installation (the folder with steamapps/)
    ///   ACTOOLS_AC_ROOT      AC installation folder
    ///   ACTOOLS_COMPAT_DATA  AC's compatdata folder (the one holding pfx/)
    ///   ACTOOLS_PROTON       Proton to use: a tool name (e.g. Proton-GE-git), its folder, or its "proton" script
    /// </summary>
    public sealed class ProtonEnvironment {
        public const string AppId = "244210";

        private static ProtonEnvironment _instance;
        public static ProtonEnvironment Instance => _instance ??= new ProtonEnvironment();

        /// <summary>Forget cached values, for example after the user changes settings.</summary>
        public static void Reset() => _instance = null;

        /// <summary>Proton build picked in the app’s settings (a tool name, folder or script); ACTOOLS_PROTON still wins.</summary>
        [CanBeNull]
        public static string PreferredProton { get; set; }

        /// <summary>AC’s folder picked in the app (its settings, or when AC wasn’t found); ACTOOLS_AC_ROOT still wins.</summary>
        [CanBeNull]
        public static string PreferredAcRoot { get; set; }

        private readonly Lazy<string> _steamRoot;
        private readonly Lazy<string[]> _libraries;
        private readonly Lazy<string> _acLibrary;
        private readonly Lazy<string> _acRoot;
        private readonly Lazy<string> _compatData;
        private readonly Lazy<string> _protonScript;

        private ProtonEnvironment() {
            _steamRoot = new Lazy<string>(FindSteamRoot);
            _libraries = new Lazy<string[]>(FindLibraries);
            _acLibrary = new Lazy<string>(FindAcLibrary);
            _acRoot = new Lazy<string>(FindAcRoot);
            _compatData = new Lazy<string>(FindCompatData);
            _protonScript = new Lazy<string>(FindProtonScript);
        }

        [CanBeNull]
        public string SteamRoot => _steamRoot.Value;

        [NotNull]
        public IReadOnlyList<string> SteamLibraries => _libraries.Value;

        [CanBeNull]
        public string AcRoot => _acRoot.Value;

        /// <summary>AC’s folder according to Steam, whatever was picked.</summary>
        [CanBeNull]
        public string DetectedAcRoot => FindAcRootInSteam();

        /// <summary>Command starting the Steam installation in use: Flatpak and Snap ones have no “steam” of their own.</summary>
        [NotNull]
        public string[] SteamCommand {
            get {
                var root = (SteamRoot ?? "") + "/";
                if (root.Contains($"/.var/app/{FlatpakId}/")) return new[] { "flatpak", "run", FlatpakId };
                if (root.Contains("/snap/steam/")) return new[] { "snap", "run", "steam" };
                return new[] { "steam" };
            }
        }

        /// <summary>…/steamapps/compatdata/244210</summary>
        [CanBeNull]
        public string CompatDataPath => _compatData.Value;

        [CanBeNull]
        public string PrefixPath => CompatDataPath == null ? null : Path.Combine(CompatDataPath, "pfx");

        /// <summary>The Windows “Documents” folder inside the prefix. Falls back to ~/Documents if there is no prefix yet.</summary>
        [NotNull]
        public string PrefixDocumentsDirectory {
            get {
                if (PrefixPath != null) {
                    var user = Path.Combine(PrefixPath, "drive_c", "users", "steamuser");
                    foreach (var name in new[] { "Documents", "My Documents" }) {
                        var candidate = Path.Combine(user, name);
                        if (Directory.Exists(candidate)) return candidate;
                    }
                    return Path.Combine(user, "Documents");
                }
                var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                return string.IsNullOrEmpty(documents) ? Path.Combine(Home, "Documents") : documents; // empty if it doesn’t exist
            }
        }

        /// <summary>
        /// A Linux path as AC (under Proton) sees it: inside the prefix’s drive_c it’s “C:\…”, anything else is on
        /// Wine’s “Z:” drive (the whole file system). For values AC or CSP read themselves, such as a setup to load.
        /// </summary>
        [CanBeNull]
        public string ToWindowsPath([CanBeNull] string path) {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || path.Length > 1 && path[1] == ':') return path;
            var full = Path.GetFullPath(path);
            if (PrefixPath != null) {
                var driveC = Path.GetFullPath(Path.Combine(PrefixPath, "drive_c")) + "/";
                if (full.StartsWith(driveC, StringComparison.Ordinal)) {
                    return @"C:\" + full.Substring(driveC.Length).Replace('/', '\\');
                }
            }
            return "Z:" + full.Replace('/', '\\');
        }

        /// <summary>Path to the “proton” launcher script of the Proton build AC should run with.</summary>
        [CanBeNull]
        public string ProtonScript => _protonScript.Value;

        #region Lookup
        private static string Env(string name) {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        private static string Resolve(string path) {
            try {
                var info = new DirectoryInfo(path);
                var target = info.ResolveLinkTarget(true);
                return target?.FullName ?? info.FullName;
            } catch (Exception) {
                return path;
            }
        }

        private const string FlatpakId = "com.valvesoftware.Steam";
        private static readonly string Manifest = Path.Combine("steamapps", $"appmanifest_{AppId}.acf");

        /// <summary>All Steam installations of this user: there might be several, such as leftovers of one replaced by Flatpak’s.</summary>
        private static string[] FindSteamRoots() {
            return new[] {
                Path.Combine(Home, ".local", "share", "Steam"),
                Path.Combine(Home, ".steam", "steam"),
                Path.Combine(Home, ".steam", "root"),
                Path.Combine(Home, ".var", "app", FlatpakId, ".local", "share", "Steam"),
                Path.Combine(Home, "snap", "steam", "common", ".local", "share", "Steam"),
            }.Where(x => Directory.Exists(Path.Combine(x, "steamapps"))).Select(Resolve).Distinct().ToArray();
        }

        private static string FindSteamRoot() {
            var overridden = Env("ACTOOLS_STEAM_ROOT");
            if (overridden != null) return overridden;

            // The one with the picked AC folder, then one with AC installed, then any.
            var roots = FindSteamRoots();
            var picked = LibraryOf(PickedAcRoot);
            return (picked == null ? null : roots.FirstOrDefault(x => LibrariesOf(x).Contains(picked)))
                    ?? roots.FirstOrDefault(x => LibrariesOf(x).Any(y => File.Exists(Path.Combine(y, Manifest))))
                    ?? roots.FirstOrDefault();
        }

        private static string[] LibrariesOf([CanBeNull] string steamRoot) {
            var result = new List<string>();
            if (steamRoot != null) {
                result.Add(steamRoot);
                try {
                    var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdf)) {
                        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"(.+?)\"")) {
                            result.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                        }
                    }
                } catch (Exception e) {
                    AcToolsLogging.Write(e);
                }
            }
            return result.Where(Directory.Exists).Select(Resolve).Distinct().ToArray();
        }

        private string[] FindLibraries() => LibrariesOf(SteamRoot);

        [CanBeNull]
        private static string PickedAcRoot => PreferredAcRoot != null && Directory.Exists(PreferredAcRoot) ? PreferredAcRoot : null;

        /// <summary>Steam library an AC folder is in (…/steamapps/common/assettocorsa), or null if it’s outside of Steam.</summary>
        [CanBeNull]
        private static string LibraryOf([CanBeNull] string acRoot) {
            if (acRoot == null) return null;
            var common = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(acRoot)));
            return common?.Name == "common" && common.Parent?.Name == "steamapps" && common.Parent.Parent != null
                    ? Resolve(common.Parent.Parent.FullName) : null;
        }

        private string FindAcLibrary() {
            return SteamLibraries.FirstOrDefault(x => File.Exists(Path.Combine(x, Manifest)));
        }

        private string FindAcRoot() {
            return Env("ACTOOLS_AC_ROOT") ?? PickedAcRoot ?? FindAcRootInSteam();
        }

        private string FindAcRootInSteam() {
            if (_acLibrary.Value == null) return null;

            var installDir = "assettocorsa";
            try {
                var manifest = File.ReadAllText(Path.Combine(_acLibrary.Value, Manifest));
                var m = Regex.Match(manifest, "\"installdir\"\\s+\"(.+?)\"");
                if (m.Success) installDir = m.Groups[1].Value;
            } catch (Exception e) {
                AcToolsLogging.Write(e);
            }

            var root = Path.Combine(_acLibrary.Value, "steamapps", "common", installDir);
            return Directory.Exists(root) ? root : null;
        }

        private string FindCompatData() {
            var overridden = Env("ACTOOLS_COMPAT_DATA");
            if (overridden != null) return overridden;

            // Steam keeps the prefix in the library the game is installed into, but check the others too.
            var libraries = new[] { LibraryOf(AcRoot), _acLibrary.Value }.Concat(SteamLibraries).Where(x => x != null);
            return libraries.Select(x => Path.Combine(x, "steamapps", "compatdata", AppId)).FirstOrDefault(Directory.Exists);
        }

        private IEnumerable<string> CompatToolDirectories() {
            var dirs = new List<string>();
            if (SteamRoot != null) dirs.Add(Path.Combine(SteamRoot, "compatibilitytools.d"));
            dirs.Add(Path.Combine(Home, ".steam", "root", "compatibilitytools.d"));
            dirs.Add("/usr/local/share/steam/compatibilitytools.d");
            dirs.Add("/usr/share/steam/compatibilitytools.d");
            return dirs.Where(Directory.Exists).Select(Resolve).Distinct();
        }

        /// <summary>All Proton builds Steam knows of, keyed by internal tool name (case-insensitive).</summary>
        [NotNull]
        public IReadOnlyDictionary<string, string> FindProtonBuilds() {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Custom tools: each folder has compatibilitytool.vdf naming the tool.
            foreach (var dir in CompatToolDirectories()) {
                foreach (var tool in Directory.GetDirectories(dir)) {
                    var script = Path.Combine(tool, "proton");
                    if (!File.Exists(script)) continue;

                    var manifest = Path.Combine(tool, "compatibilitytool.vdf");
                    var name = Path.GetFileName(tool);
                    if (File.Exists(manifest)) {
                        var m = Regex.Match(File.ReadAllText(manifest), "\"compat_tools\"\\s*\\{\\s*\"(.+?)\"");
                        if (m.Success) name = m.Groups[1].Value;
                    }
                    result.TryAdd(name, script);
                    result.TryAdd(Path.GetFileName(tool), script);
                }
            }

            // Valve's own Proton builds installed as Steam apps.
            foreach (var library in SteamLibraries) {
                var common = Path.Combine(library, "steamapps", "common");
                if (!Directory.Exists(common)) continue;
                foreach (var tool in Directory.GetDirectories(common, "Proton*")) {
                    var script = Path.Combine(tool, "proton");
                    if (File.Exists(script)) result.TryAdd(Path.GetFileName(tool), script);
                }
            }

            return result;
        }

        /// <summary>The tool Steam is set to use for AC (per-game mapping, then the global default).</summary>
        [CanBeNull]
        public string FindSteamMappedTool() {
            if (SteamRoot == null) return null;
            var config = Path.Combine(SteamRoot, "config", "config.vdf");
            if (!File.Exists(config)) return null;

            var text = File.ReadAllText(config);
            var section = Regex.Match(text, "\"CompatToolMapping\"\\s*\\{");
            if (!section.Success) return null;
            // Cut out just this section by matching braces, so blocks elsewhere in the file are not picked up.
            var start = section.Index + section.Length;
            var end = start;
            for (var depth = 1; end < text.Length && depth > 0; end++) {
                if (text[end] == '{') depth++;
                else if (text[end] == '}') depth--;
            }
            var body = text.Substring(start, end - start);

            string Lookup(string appId) {
                var m = Regex.Match(body, $"^\\s*\"{appId}\"\\s*\\{{[^}}]*?\"name\"\\s+\"(.*?)\"", RegexOptions.Multiline);
                return m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : null;
            }

            return Lookup(AppId) ?? Lookup("0");
        }

        /// <summary>
        /// Steam’s settings call Valve’s builds “proton_experimental”, “proton_9” or “proton_63”, while their folders are
        /// “Proton - Experimental”, “Proton 9.0 (Beta)” and “Proton 6.3” (and nothing in them has the other name).
        /// </summary>
        private static bool IsValveTool([NotNull] string toolName, [NotNull] string folderName) {
            var tool = Regex.Match(toolName, @"^proton[_-]([a-z]+|\d+)(?:_beta)?$", RegexOptions.IgnoreCase);
            if (!tool.Success) return false;

            var id = tool.Groups[1].Value;
            var version = Regex.Match(folderName, @"^Proton (\d+)\.(\d+)\b", RegexOptions.IgnoreCase);
            if (version.Success) {
                return id == version.Groups[1].Value + version.Groups[2].Value || version.Groups[2].Value == "0" && id == version.Groups[1].Value;
            }

            var named = Regex.Match(folderName, @"^Proton (?:- )?([a-z]+)$", RegexOptions.IgnoreCase);
            return named.Success && string.Equals(id, named.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The build AC’s prefix was last used with: Proton writes paths to its own files into config_info there.</summary>
        [CanBeNull]
        private string FindPrefixProton() {
            try {
                var info = CompatDataPath == null ? null : Path.Combine(CompatDataPath, "config_info");
                if (info == null || !File.Exists(info)) return null;
                return File.ReadLines(info).Select(x => Regex.Match(x, "^(/.+?)/(?:files|dist)/")).Where(x => x.Success)
                        .Select(x => Path.Combine(x.Groups[1].Value, "proton")).FirstOrDefault(File.Exists);
            } catch (Exception e) {
                AcToolsLogging.Write(e);
                return null;
            }
        }

        private static Version ValveVersion(string folderName) {
            var m = Regex.Match(folderName, @"^Proton (\d+\.\d+)\b", RegexOptions.IgnoreCase);
            return m.Success && Version.TryParse(m.Groups[1].Value, out var v) ? v : new Version(0, 0);
        }

        private string FindProtonScript() {
            var builds = FindProtonBuilds();

            string FromSpec(string spec) {
                if (spec == null) return null;
                if (File.Exists(spec)) return spec;
                if (Directory.Exists(spec) && File.Exists(Path.Combine(spec, "proton"))) return Path.Combine(spec, "proton");
                return builds.TryGetValue(spec, out var s) ? s : builds.Where(x => IsValveTool(spec, x.Key)).Select(x => x.Value).FirstOrDefault();
            }

            // A prefix set up by one build might not work with another, so without a choice in Steam AC stays with its last one.
            return FromSpec(Env("ACTOOLS_PROTON"))
                    ?? FromSpec(PreferredProton)
                    ?? FromSpec(FindSteamMappedTool())
                    ?? FindPrefixProton()
                    ?? FromSpec("Proton-GE-git")
                    ?? builds.OrderByDescending(x => ValveVersion(x.Key)).Select(x => x.Value).FirstOrDefault();
        }
        #endregion

        public override string ToString() {
            return $"Steam: {SteamRoot ?? "?"}\nStart: {string.Join(" ", SteamCommand)}\nAC: {AcRoot ?? "?"}\nPrefix: {PrefixPath ?? "?"}\n"
                    + $"Documents: {PrefixDocumentsDirectory}\nProton: {ProtonScript ?? "?"} (Steam mapping: {FindSteamMappedTool() ?? "none"})";
        }
    }
}
