using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcManager.Tools.ContentInstallation;
using AcManager.Tools.ContentInstallation.Entries;
using AcManager.Tools.Managers;
using AcManager.Tools.Platform;
using AcTools.Utils.Helpers;

namespace AcToolsCli {
    /// <summary>
    /// “scan” and “install” for any number of archives and folders, through CM’s installer: everything is scanned first,
    /// then installed one by one. What’s already in AC is left alone unless asked, and if several archives have the same
    /// car or track, only the newest version is taken.
    /// </summary>
    internal static class BulkInstall {
        private static readonly string[] ArchiveExtensions = { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz" };

        private class Source {
            public string Path;
            public ContentInstallationEntry Entry;
            public Task<bool> Run;
            public string Name => System.IO.Path.GetFileName(Path);
            public bool Waiting => Entry.WaitingForConfirmation;
            public readonly List<ContentEntryBase> ToInstall = new List<ContentEntryBase>();
        }

        public static int Run(IReadOnlyList<string> args, bool install) {
            var update = args.Contains("--update");
            var scripts = args.Contains("--with-scripts");
            var unknown = args.FirstOrDefault(x => x.StartsWith("--") && x != "--update" && x != "--with-scripts");
            var given = args.Where(x => !x.StartsWith("--")).ToList();
            if (unknown != null || given.Count == 0) {
                Console.Error.WriteLine(unknown != null ? $"Unknown option: {unknown}"
                        : $"Usage: {(install ? "install" : "scan")} <archives or folders…> [--update] [--with-scripts]");
                return 2;
            }

            var missing = given.Where(x => !File.Exists(x) && !Directory.Exists(x)).ToList();
            if (missing.Count > 0) {
                Console.Error.WriteLine($"Not found: {string.Join(", ", missing)}");
                return 2;
            }

            var paths = given.SelectMany(Expand).Distinct().ToList();
            return Pump.Run(() => RunAsync(paths, install, update, scripts));
        }

        /// <summary>A folder with nothing but archives in it stands for these archives; any other folder is a mod itself.</summary>
        private static IEnumerable<string> Expand(string path) {
            path = Path.GetFullPath(path);
            if (!Directory.Exists(path) || Directory.EnumerateDirectories(path).Any()) return new[] { path };
            var files = Directory.GetFiles(path).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            return files.Count > 0 && files.All(IsArchive) ? files : new List<string> { path };
        }

        private static bool IsArchive(string file) => ArchiveExtensions.Contains(Path.GetExtension(file).ToLowerInvariant());

        private static async Task<int> RunAsync(List<string> paths, bool install, bool update, bool scripts) {
            LinuxBootstrap.Initialize(Path.Combine(Path.GetTempPath(), $"actools-cli-{Environment.UserName}"), false);
            Console.WriteLine($"AC folder: {AcRootDirectory.Instance.Value ?? "not found"}");
            if (AcRootDirectory.Instance.Value == null) return 2;
            await CarsManager.Instance.EnsureLoadedAsync();
            await TracksManager.Instance.EnsureLoadedAsync();

            // First Ctrl+C: finish the current archive and stop. Second: quit right away.
            var stop = false;
            Console.CancelKeyPress += (s, e) => {
                if (stop) return;
                stop = e.Cancel = true;
                Console.WriteLine("Stopping after the current archive (press Ctrl+C again to quit now)…");
            };

            var failed = new List<string>();
            var installed = 0;
            var taken = new Dictionary<string, (string Version, string From)>();

            async Task<List<Source>> PassAsync(IReadOnlyList<string> toScan, bool lastPass) {
                Console.WriteLine($"Scanning {toScan.Count} source{(toScan.Count == 1 ? "" : "s")}…");
                var sources = new List<Source>();
                var nothing = new List<Source>();
                var parameters = scripts ? ContentInstallationParams.DefaultWithExecutables : ContentInstallationParams.DefaultWithoutExecutables;
                foreach (var path in toScan) {
                    // CM’s installer scans a couple at a time, the rest waits.
                    var run = ContentInstallationManager.Instance.InstallAsync(path, AddInstallMode.ForceNewTask, parameters);
                    sources.Add(new Source { Path = path, Run = run, Entry = ContentInstallationManager.Instance.DownloadList.Last() });
                }

                for (var i = 0; i < sources.Count; i++) {
                    var source = sources[i];
                    while (!stop && !source.Waiting && !source.Run.IsCompleted && !source.Entry.IsPasswordRequired) await Task.Delay(50);
                    if (stop) break;

                    Console.WriteLine($"[{i + 1}/{sources.Count}] {source.Name}");
                    if (source.Waiting) {
                        foreach (var found in source.Entry.Entries) {
                            Console.WriteLine($"  {found.GenericModTypeName}: {found.DisplayName} (id {found.DisplayId}, {(found.IsNew ? "new" : "update")}"
                                    + $"{(found.Version == null ? "" : $", version {found.Version}")})");
                        }
                    } else if (source.Entry.IsPasswordRequired) {
                        failed.Add($"{source.Name}: needs a password (install it in the app)");
                        Console.WriteLine("  needs a password");
                        source.Entry.CancelCommand.Execute();
                    } else {
                        nothing.Add(source);
                        Console.WriteLine($"  {source.Entry.FailedMessage ?? "nothing found that can be installed"}");
                    }
                }

                if (stop) {
                    CancelAll(sources);
                    return nothing;
                }

                Plan(sources, taken, update, scripts);
                var ready = sources.Where(x => x.ToInstall.Count > 0).ToList();
                foreach (var source in sources.Where(x => x.Waiting && x.ToInstall.Count == 0)) source.Entry.CancelCommand.Execute();
                Console.WriteLine($"To install: {ready.Sum(x => x.ToInstall.Count)} from {ready.Count} source{(ready.Count == 1 ? "" : "s")}");
                if (!install) CancelAll(sources);

                for (var i = 0; install && i < ready.Count && !stop; i++) {
                    var source = ready[i];
                    Console.Write($"Installing [{i + 1}/{ready.Count}] {source.Name}… ");
                    source.Entry.ConfirmCommand.Execute();
                    if (await source.Run && source.Entry.FailedMessage == null) {
                        installed += source.ToInstall.Count;
                        Console.WriteLine("done");
                    } else {
                        failed.Add($"{source.Name}: {source.Entry.FailedMessage ?? "not installed"}");
                        Console.WriteLine(source.Entry.FailedMessage ?? "not installed");
                    }
                }
                if (stop) CancelAll(sources);

                if (lastPass) failed.AddRange(nothing.Select(x => $"{x.Name}: {x.Entry.FailedMessage ?? "nothing found that can be installed"}"));
                return nothing;
            }

            var leftovers = await PassAsync(paths, !install);
            if (install && !stop && leftovers.Count > 0) {
                if (installed > 0) {
                    // Skins are only recognised once their car is there, and it might have come with this very batch.
                    Console.WriteLine();
                    Console.WriteLine("Looking again at the ones without anything found, now with the new content installed.");
                    await CarsManager.Instance.SyncWithDiskAsync();
                    await TracksManager.Instance.SyncWithDiskAsync();
                    await PassAsync(leftovers.Select(x => x.Path).ToList(), true);
                } else {
                    failed.AddRange(leftovers.Select(x => $"{x.Name}: {x.Entry.FailedMessage ?? "nothing found that can be installed"}"));
                }
            }

            Console.WriteLine();
            if (install) Console.WriteLine($"Installed: {installed}{(stop ? " (stopped early)" : "")}");
            if (failed.Count > 0) {
                Console.WriteLine($"Not usable ({failed.Count}):");
                foreach (var line in failed) Console.WriteLine($"  {line}");
            }
            return stop || install && (failed.Count > 0) ? 1 : 0;
        }

        private static void CancelAll(IEnumerable<Source> sources) {
            foreach (var source in sources.Where(x => !x.Run.IsCompleted)) source.Entry.CancelCommand.Execute();
        }

        /// <summary>Same type, place (NewFormat names the car of a skin) and ID: the same thing in AC’s folder.</summary>
        private static string GetKey(ContentEntryBase entry) => $"{entry.GetType().Name}|{entry.NewFormat}|{entry.Id.ToLowerInvariant()}";

        private static void Plan(List<Source> sources, Dictionary<string, (string Version, string From)> taken, bool update, bool scripts) {
            var skipped = new List<string>();
            var newest = new Dictionary<string, (string Version, string From)>(taken);
            var candidates = new List<(Source Source, ContentEntryBase Entry)>();
            foreach (var source in sources.Where(x => x.Waiting)) {
                foreach (var entry in source.Entry.Entries) {
                    entry.Active = false;
                    var label = $"{entry.Name} ({entry.DisplayId}) from {source.Name}";
                    if (!scripts && entry is PythonAppContentEntry) {
                        skipped.Add($"{label}: an app with scripts or programs, add --with-scripts if you trust it");
                    } else if (!entry.IsNew && !update) {
                        skipped.Add($"{label}: already in AC{(entry.IsNewer ? $", but this one is newer ({entry.ExistingVersion ?? "no version"} → {entry.Version})" : "")}");
                    } else if (!entry.IsNew && entry.IsOlder) {
                        skipped.Add($"{label}: older than the one in AC ({entry.Version ?? "no version"}, AC has {entry.ExistingVersion})");
                    } else {
                        candidates.Add((source, entry));
                        var key = GetKey(entry);
                        if (!newest.TryGetValue(key, out var best) || !taken.ContainsKey(key) && entry.Version.IsVersionNewerThan(best.Version)) {
                            newest[key] = (entry.Version, source.Path);
                        }
                    }
                }
            }

            foreach (var (source, entry) in candidates) {
                var key = GetKey(entry);
                if (newest[key].From == source.Path && taken.TryAdd(key, newest[key])) {
                    entry.Active = true;
                    source.ToInstall.Add(entry);
                } else {
                    skipped.Add($"{entry.Name} ({entry.DisplayId}, {entry.Version ?? "no version"}) from {source.Name}: "
                            + $"taken from {Path.GetFileName(newest[key].From)} ({newest[key].Version ?? "no version"}) instead");
                }
            }

            Console.WriteLine();
            if (skipped.Count > 0) {
                Console.WriteLine($"Skipped ({skipped.Count}):");
                foreach (var line in skipped) Console.WriteLine($"  {line}");
            }
        }

        /// <summary>One thread for all of CM’s code, as in the app: its lists aren’t made for changes from several threads.</summary>
        private sealed class Pump : SynchronizationContext {
            private readonly BlockingCollection<(SendOrPostCallback Callback, object State)> _queue = new BlockingCollection<(SendOrPostCallback, object)>();

            public override void Post(SendOrPostCallback d, object state) => _queue.Add((d, state));

            public static int Run(Func<Task<int>> action) {
                var pump = new Pump();
                SetSynchronizationContext(pump);
                var task = action();
                task.ContinueWith(_ => pump.Post(x => { }, null), TaskScheduler.Default);
                while (!task.IsCompleted) {
                    var (callback, state) = pump._queue.Take();
                    callback(state);
                }
                return task.GetAwaiter().GetResult();
            }
        }
    }
}
