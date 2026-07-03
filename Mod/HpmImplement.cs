using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using HCore.Modules.Base;

namespace HCore.Packages.Hpm.Mod;

public sealed class HpmImplement : BaseImplement, IOneshotCommand
{
    private string[] _args = [];

    public void SetArguments(string[] args) => _args = args;

    public void Run()
    {
        if (_args.Length < 2)
        {
            Console.WriteLine("usage: hpm install|list|remove|pack|rebuild [args]");
            return;
        }

        switch (_args[1].ToLowerInvariant())
        {
            case "install": Install(_args.Skip(2).ToArray()); return;
            case "list":    List();                            return;
            case "remove":  Remove(_args.Skip(2).ToArray());   return;
            case "pack":    Pack(_args.Skip(2).ToArray());     return;
            case "rebuild": Rebuild(_args.Skip(2).ToArray());  return;
            default:
                Console.WriteLine($"hpm: unknown sub-command '{_args[1]}'");
                return;
        }
    }

    // ── install ────────────────────────────────────────────────────────

    private void Install(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("usage: hpm install <path-to-hpk>");
            return;
        }

        var hpkPath = Vfs.ResolvePath(args[0]);
        if (!Vfs.Exists(hpkPath))
        {
            Console.WriteLine($"hpm install: file not found: {hpkPath}");
            return;
        }

        // Read manifest
        PackageManifest manifest;
        using (var stream = Vfs.OpenFileStream(hpkPath, FileMode.Open, FileAccess.Read))
        {
            manifest = HpkArchive.ReadManifest(stream);
        }

        // Resolve dependencies
        ResolveDependencies(manifest);

        // Run pre-install script
        RunScript(hpkPath, "scripts/preinst.hsh");

        // Extract
        var dest = $"/packs/{manifest.Name}";
        Console.WriteLine($"hpm: installing {manifest.Name} v{manifest.Version}...");
        using (var stream = Vfs.OpenFileStream(hpkPath, FileMode.Open, FileAccess.Read))
        {
            HpkArchive.Extract(stream, dest, Vfs);
        }

        // Merge etc/ overlay
        MergeEtcOverlay(manifest.Name);

        // Run post-install script
        RunScript(hpkPath, "scripts/postinst.hsh");

        Console.WriteLine($"hpm: installed {manifest.Name} v{manifest.Version} to {dest}");
        Console.WriteLine("Restart the shell for new commands to appear.");
    }

    private void ResolveDependencies(PackageManifest manifest)
    {
        if (manifest.Requires is null || manifest.Requires.Count == 0)
            return;

        foreach (var (depName, versionRange) in manifest.Requires)
        {
            if (IsPackageInstalled(depName))
            {
                Console.WriteLine($"hpm: dependency '{depName}' already installed.");
                continue;
            }

            // Try local peer repo path
            var localHpk = FindLocalHpk(depName);
            if (localHpk is not null)
            {
                Console.WriteLine($"hpm: installing dependency '{depName}' from {localHpk}...");
                Install(new[] { localHpk });
            }
            else
            {
                Console.WriteLine($"hpm: warning — dependency '{depName}' ({versionRange}) not installed.");
                Console.WriteLine($"  Install it manually: hpm install <{depName}.hpk>");
            }
        }
    }

    private bool IsPackageInstalled(string packageName)
        => Vfs.DirectoryExists($"/packs/{packageName}");

    private static string? FindLocalHpk(string packageName)
    {
        // Check alongside the kernel in the workspace
        var workspaceRoot = FindWorkspaceRoot();
        if (workspaceRoot is null) return null;

        var candidates = new[]
        {
            Path.Combine(workspaceRoot, $"{packageName}.hpk"),
            Path.Combine(workspaceRoot, "FS", $"{packageName}.hpk"),
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c))
                return c;
        }

        return null;
    }

    private static string? FindWorkspaceRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && dir.Length > 0)
        {
            if (Directory.Exists(Path.Combine(dir, "src")))
                return dir;

            var parent = Path.GetDirectoryName(dir);
            if (parent == dir) break;
            dir = parent;
        }
        return null;
    }

    // ── scripts ────────────────────────────────────────────────────────

    private void RunScript(string hpkPath, string scriptEntry)
    {
        // Check if the .hpk contains this script
        string? scriptContent = null;
        using (var stream = Vfs.OpenFileStream(hpkPath, FileMode.Open, FileAccess.Read))
        using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
        using (var reader = new TarReader(gzip))
        {
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.Name == scriptEntry && entry.DataStream is not null)
                {
                    using var ms = new MemoryStream();
                    entry.DataStream.CopyTo(ms);
                    scriptContent = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                    break;
                }
            }
        }

        if (scriptContent is null) return;

        // Write the script to a temp location in /tmp/ so the shell can run it
        var tmpPath = $"/tmp/hpm_{Path.GetFileNameWithoutExtension(scriptEntry)}.hsh";
        if (!Vfs.DirectoryExists("/tmp"))
            Vfs.CreateDirectory("/tmp");

        using (var tmpStream = Vfs.OpenFileStream(tmpPath, FileMode.Create, FileAccess.Write))
        using (var writer = new StreamWriter(tmpStream))
        {
            writer.Write(scriptContent);
        }

        Console.WriteLine($"hpm: running {scriptEntry}...");
        try
        {
            var shell = Host.GetModuleInterface<IShell>("init/console");
            shell.RunScript(tmpPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"hpm: script {scriptEntry} failed: {ex.Message}");
        }
        finally
        {
            try { Vfs.DeleteFile(tmpPath); } catch { }
        }
    }

    // ── etc/ overlay ───────────────────────────────────────────────────

    private void MergeEtcOverlay(string packageName)
    {
        var etcSrc = $"/packs/{packageName}/etc";
        if (!Vfs.DirectoryExists(etcSrc)) return;

        MergeDirectory(etcSrc, "/etc");
    }

    private void MergeDirectory(string src, string dest)
    {
        foreach (var entry in Vfs.ListDirectory(src))
        {
            var srcPath = $"{src}/{entry}";
            var destPath = $"{dest}/{entry}";

            if (Vfs.DirectoryExists(srcPath))
            {
                if (!Vfs.DirectoryExists(destPath))
                    Vfs.CreateDirectory(destPath);

                MergeDirectory(srcPath, destPath);
            }
            else
            {
                var destDir = destPath[..destPath.LastIndexOf('/')];
                if (!Vfs.DirectoryExists(destDir))
                    Vfs.CreateDirectory(destDir);

                using var srcStream = Vfs.OpenFileStream(srcPath, FileMode.Open, FileAccess.Read);
                using var destStream = Vfs.OpenFileStream(destPath, FileMode.Create, FileAccess.Write);
                srcStream.CopyTo(destStream);
            }
        }
    }

    // ── list ───────────────────────────────────────────────────────────

    private void List()
    {
        Console.WriteLine("Installed packages:");
        try
        {
            foreach (var pack in Vfs.ListDirectory("/packs"))
            {
                var manifestPath = $"/packs/{pack}/manifest.json";
                if (Vfs.Exists(manifestPath))
                {
                    try
                    {
                        var json = Vfs.ReadAllText(manifestPath);
                        var doc = JsonDocument.Parse(json);
                        var name = doc.RootElement.GetProperty("name").GetString();
                        var version = "?";
                        if (doc.RootElement.TryGetProperty("version", out var v))
                            version = v.GetString() ?? "?";

                        var deps = "";
                        if (doc.RootElement.TryGetProperty("requires", out var req))
                        {
                            var depNames = new List<string>();
                            foreach (var dep in req.EnumerateObject())
                                depNames.Add($"{dep.Name} {dep.Value.GetString()}");
                            if (depNames.Count > 0)
                                deps = $"  (needs: {string.Join(", ", depNames)})";
                        }

                        Console.WriteLine($"  {name}  v{version}{deps}");
                    }
                    catch
                    {
                        Console.WriteLine($"  {pack}  (invalid manifest)");
                    }
                }
                else
                {
                    Console.WriteLine($"  {pack}  (no manifest)");
                }
            }
        }
        catch
        {
            Console.WriteLine("  (unable to list /packs)");
        }
    }

    // ── remove ─────────────────────────────────────────────────────────

    private void Remove(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("usage: hpm remove <package-name>");
            return;
        }

        var packPath = $"/packs/{args[0]}";
        if (!Vfs.DirectoryExists(packPath))
        {
            Console.WriteLine($"hpm remove: package not found: {args[0]}");
            return;
        }

        // Run pre-remove script if exists on disk
        var prermPath = $"{packPath}/scripts/prerm.hsh";
        if (Vfs.Exists(prermPath))
        {
            try
            {
                var shell = Host.GetModuleInterface<IShell>("init/console");
                shell.RunScript(prermPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"hpm: prerm script failed: {ex.Message}");
            }
        }

        Vfs.DeleteDirectory(packPath, recursive: true);
        Console.WriteLine($"hpm: removed {args[0]}");
        Console.WriteLine("Restart the shell for command changes to take effect.");
    }

    // ── pack ───────────────────────────────────────────────────────────

    private void Pack(string[] args)
    {
        var withSource = false;
        var projectArg = new List<string>();

        foreach (var a in args)
        {
            if (a == "--with-source")
                withSource = true;
            else
                projectArg.Add(a);
        }

        if (projectArg.Count < 1)
        {
            Console.WriteLine("usage: hpm pack [--with-source] <project-directory>");
            return;
        }

        var projectPath = projectArg[0];
        if (!Directory.Exists(projectPath))
        {
            Console.WriteLine($"hpm pack: directory not found: {projectPath}");
            return;
        }

        var manifestPath = Path.Combine(projectPath, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            Console.WriteLine("hpm pack: manifest.json not found in project directory");
            return;
        }

        string packName;
        string packVersion;
        try
        {
            var json = File.ReadAllText(manifestPath);
            var doc = JsonDocument.Parse(json);
            packName = doc.RootElement.GetProperty("name").GetString()!;
            packVersion = doc.RootElement.TryGetProperty("version", out var v)
                ? v.GetString() ?? "0.0.0"
                : "0.0.0";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"hpm pack: failed to read manifest.json: {ex.Message}");
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"hpm-build-{Guid.NewGuid():N}");
        var libDir = Path.Combine(tempDir, "lib");
        Directory.CreateDirectory(libDir);

        try
        {
            Console.WriteLine($"hpm pack: building {projectPath}...");

            var psi = new ProcessStartInfo("dotnet", $"publish -c Release -o {libDir}")
            {
                WorkingDirectory = projectPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(psi)!;
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                var err = process.StandardError.ReadToEnd();
                Console.WriteLine($"hpm pack: dotnet publish failed with exit code {process.ExitCode}");
                if (err.Length > 0) Console.WriteLine(err);
                return;
            }

            // Copy metadata into temp root
            File.Copy(manifestPath, Path.Combine(tempDir, "manifest.json"), overwrite: true);

            var mpdPath = Path.Combine(projectPath, "mpd");
            if (File.Exists(mpdPath))
                File.Copy(mpdPath, Path.Combine(tempDir, "mpd"), overwrite: true);

            // Copy etc/ overlay if exists
            var etcDir = Path.Combine(projectPath, "etc");
            if (Directory.Exists(etcDir))
                CopyHostDirectory(etcDir, Path.Combine(tempDir, "etc"));

            // Copy scripts/ if exists
            var scriptsDir = Path.Combine(projectPath, "scripts");
            if (Directory.Exists(scriptsDir))
                CopyHostDirectory(scriptsDir, Path.Combine(tempDir, "scripts"));

            // Copy src/ if --with-source
            if (withSource)
            {
                var srcDir = Path.Combine(projectPath, "src");
                var tempSrcDir = Path.Combine(tempDir, "src");
                Directory.CreateDirectory(tempSrcDir);

                if (Directory.Exists(srcDir))
                {
                    Console.WriteLine("hpm pack: including source code...");
                    CopyHostDirectory(srcDir, tempSrcDir);
                }

                // Also include .csproj at root for standalone rebuild
                foreach (var csproj in Directory.GetFiles(projectPath, "*.csproj"))
                    File.Copy(csproj, Path.Combine(tempSrcDir, Path.GetFileName(csproj)), overwrite: true);
            }

            // Create .hpk (tar.gz)
            var outputFile = $"{packName}-{packVersion}.hpk";
            Console.WriteLine($"hpm pack: packaging {outputFile}...");

            using var fs = new FileStream(outputFile, FileMode.Create);
            using var gzip = new GZipStream(fs, CompressionLevel.Optimal);
            using var writer = new TarWriter(gzip);

            foreach (var file in Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories))
            {
                var relPath = Path.GetRelativePath(tempDir, file)
                    .Replace('\\', '/');

                var entry = new PaxTarEntry(TarEntryType.RegularFile, relPath)
                {
                    DataStream = File.OpenRead(file)
                };
                writer.WriteEntry(entry);
            }

            Console.WriteLine($"hpm pack: created {outputFile} ({new FileInfo(outputFile).Length} bytes)");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CopyHostDirectory(string srcDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var subDir in Directory.GetDirectories(srcDir))
            CopyHostDirectory(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
    }

    // ── rebuild ────────────────────────────────────────────────────────

    private void Rebuild(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("usage: hpm rebuild <package-name> [--target-rid <rid>]");
            return;
        }

        var packageName = args[0];
        var packPath = $"/packs/{packageName}";

        if (!Vfs.DirectoryExists(packPath))
        {
            Console.WriteLine($"hpm rebuild: package not installed: {packageName}");
            return;
        }

        var srcDir = $"{packPath}/src";
        if (!Vfs.DirectoryExists(srcDir))
        {
            Console.WriteLine($"hpm rebuild: no source included in {packageName} (was it packed with --with-source?)");
            return;
        }

        // Read build command from manifest
        string? buildCmd = null;
        var manifestPath = $"{packPath}/manifest.json";
        if (Vfs.Exists(manifestPath))
        {
            try
            {
                var json = Vfs.ReadAllText(manifestPath);
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("source", out var src) &&
                    src.TryGetProperty("buildCommand", out var cmd))
                    buildCmd = cmd.GetString();
            }
            catch { }
        }

        buildCmd ??= "dotnet publish -c Release -o lib/";

        // We need to rebuild on the host filesystem since dotnet runs there.
        // Copy src/ from VFS to a temp host directory, rebuild, then copy lib/ back.
        var tempSrc = Path.Combine(Path.GetTempPath(), $"hpm-rebuild-{Guid.NewGuid():N}");
        var tempLib = Path.Combine(tempSrc, "lib");

        try
        {
            Directory.CreateDirectory(tempLib);
            CopyVfsToHost(srcDir, tempSrc);

            Console.WriteLine($"hpm rebuild: compiling {packageName}...");

            var targetRid = "";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--target-rid" && i + 1 < args.Length)
                    targetRid = $" -r {args[i + 1]}";
            }

            var psi = new ProcessStartInfo("dotnet", $"{buildCmd}{targetRid}")
            {
                WorkingDirectory = tempSrc,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(psi)!;
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                var err = process.StandardError.ReadToEnd();
                Console.WriteLine($"hpm rebuild: compilation failed with exit code {process.ExitCode}");
                if (err.Length > 0) Console.WriteLine(err);
                return;
            }

            // Replace lib/ in the VFS
            var vfsLibDir = $"{packPath}/lib";
            if (Vfs.DirectoryExists(vfsLibDir))
                Vfs.DeleteDirectory(vfsLibDir, recursive: true);

            Vfs.CreateDirectory(vfsLibDir);
            CopyHostToVfs(tempLib, vfsLibDir);

            Console.WriteLine($"hpm rebuild: {packageName} rebuilt successfully.");
            Console.WriteLine("Restart the shell for changes to take effect.");
        }
        finally
        {
            try { Directory.Delete(tempSrc, recursive: true); } catch { }
        }
    }

    private void CopyVfsToHost(string vfsDir, string hostDir)
    {
        Directory.CreateDirectory(hostDir);
        foreach (var entry in Vfs.ListDirectory(vfsDir))
        {
            var vfsPath = $"{vfsDir}/{entry}";
            var hostPath = Path.Combine(hostDir, entry);

            if (Vfs.DirectoryExists(vfsPath))
            {
                CopyVfsToHost(vfsPath, hostPath);
            }
            else
            {
                using var srcStream = Vfs.OpenFileStream(vfsPath, FileMode.Open, FileAccess.Read);
                using var destStream = new FileStream(hostPath, FileMode.Create);
                srcStream.CopyTo(destStream);
            }
        }
    }

    private void CopyHostToVfs(string hostDir, string vfsDir)
    {
        if (!Vfs.DirectoryExists(vfsDir))
            Vfs.CreateDirectory(vfsDir);

        foreach (var file in Directory.GetFiles(hostDir))
        {
            var destPath = $"{vfsDir}/{Path.GetFileName(file)}";
            using var srcStream = new FileStream(file, FileMode.Open, FileAccess.Read);
            using var destStream = Vfs.OpenFileStream(destPath, FileMode.Create, FileAccess.Write);
            srcStream.CopyTo(destStream);
        }

        foreach (var subDir in Directory.GetDirectories(hostDir))
        {
            CopyHostToVfs(subDir, $"{vfsDir}/{Path.GetFileName(subDir)}");
        }
    }
}
