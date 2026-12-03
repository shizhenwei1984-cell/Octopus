namespace Octopus.Agents;

/// <summary>
/// Directories where agent CLIs usually land, searched after the login shell's PATH. An app started from the Dock or
/// the Start menu sees only the PATH its login shell exports, so an installer that edits a file the shell does not
/// read (or that was run after Octopus started) would otherwise go unnoticed.
/// </summary>
public static class AgentSearchPaths
{
    /// <summary>
    /// The existing directories to search, most specific first, without duplicates. <paramref name="isWindows"/>
    /// selects the layout; the other parameters exist so that a test can run without touching the disk.
    /// </summary>
    public static IReadOnlyList<string> Compute(
        string home,
        bool isWindows,
        Func<string, string?> getEnv,
        Func<string, bool> directoryExists,
        Func<string, IReadOnlyList<string>> subdirectories)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void Add(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            if (seen.Contains(directory)) return;
            bool exists;
            try { exists = directoryExists(directory); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            if (!exists) return;
            seen.Add(directory);
            result.Add(directory);
        }

        // A version manager keeps one directory per installed Node; the newest first, as a shell would after `nvm use`.
        void AddVersioned(string root, string suffix)
        {
            IReadOnlyList<string> versions;
            try { versions = subdirectories(root); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            foreach (var version in versions.OrderByDescending(VersionKey, StringComparer.Ordinal))
            {
                Add(suffix.Length == 0 ? version : Path.Combine(version, suffix));
            }
        }

        // mise manages both shims and versioned installs (e.g. `mise use -g node` + `npm -g install`, or `mise use -g npm:...`).
        // A user activating mise in a shell profile may have no shims on the system PATH or may not have run `mise reshim`.
        void AddMise(string? dataDir)
        {
            if (string.IsNullOrWhiteSpace(dataDir)) return;
            Add(Path.Combine(dataDir, "shims"));
            Add(Path.Combine(dataDir, "bin"));
            var installs = Path.Combine(dataDir, "installs");
            var nodeInstalls = Path.Combine(installs, "node");
            if (isWindows)
            {
                AddVersioned(nodeInstalls, "");
                AddVersioned(nodeInstalls, "bin");
            }
            else
            {
                AddVersioned(nodeInstalls, "bin");
            }

            IReadOnlyList<string> tools;
            try { tools = subdirectories(installs); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            foreach (var tool in tools)
            {
                var toolName = FileNameOf(tool);
                if (toolName.StartsWith("npm-", StringComparison.OrdinalIgnoreCase))
                {
                    AddVersioned(tool, Path.Combine("node_modules", ".bin"));
                    AddVersioned(tool, "bin");
                    if (isWindows) AddVersioned(tool, "");
                }
            }
        }

        if (string.IsNullOrEmpty(home)) return result;

        // A user's own settings win over the defaults.
        AddEnvDirectory(Add, getEnv("npm_config_prefix"), isWindows ? "" : "bin");
        AddEnvDirectory(Add, getEnv("NPM_CONFIG_PREFIX"), isWindows ? "" : "bin");
        AddEnvDirectory(Add, getEnv("PNPM_HOME"), "");
        AddEnvDirectory(Add, getEnv("BUN_INSTALL"), "bin");
        AddEnvDirectory(Add, getEnv("VOLTA_HOME"), "bin");
        AddEnvDirectory(Add, getEnv("CARGO_HOME"), "bin");
        AddEnvDirectory(Add, getEnv("GOBIN"), "");
        AddEnvDirectory(Add, getEnv("GOPATH"), "bin");
        AddMise(getEnv("MISE_DATA_DIR"));
        var xdgDataHome = getEnv("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdgDataHome)) AddMise(Path.Combine(xdgDataHome, "mise"));

        if (isWindows)
        {
            var appData = getEnv("APPDATA") ?? Path.Combine(home, "AppData", "Roaming");
            var localAppData = getEnv("LOCALAPPDATA") ?? Path.Combine(home, "AppData", "Local");
            Add(Path.Combine(appData, "npm"));
            Add(Path.Combine(localAppData, "pnpm"));
            Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links"));
            Add(Path.Combine(localAppData, "Programs"));
            Add(Path.Combine(home, ".local", "bin"));
            Add(Path.Combine(home, ".bun", "bin"));
            Add(Path.Combine(home, ".cargo", "bin"));
            Add(Path.Combine(home, ".volta", "bin"));
            Add(Path.Combine(home, ".claude", "local"));
            Add(Path.Combine(home, "scoop", "shims"));
            Add(Path.Combine(home, "go", "bin"));
            AddMise(Path.Combine(localAppData, "mise"));
            AddMise(Path.Combine(home, ".local", "share", "mise"));
            var chocolatey = getEnv("ChocolateyInstall");
            if (!string.IsNullOrEmpty(chocolatey)) Add(Path.Combine(chocolatey, "bin"));
            var programData = getEnv("ProgramData");
            if (!string.IsNullOrEmpty(programData)) Add(Path.Combine(programData, "chocolatey", "bin"));
            var nvmSymlink = getEnv("NVM_SYMLINK");
            if (!string.IsNullOrEmpty(nvmSymlink)) Add(nvmSymlink);
            var nvmHome = getEnv("NVM_HOME");
            if (!string.IsNullOrEmpty(nvmHome)) AddVersioned(nvmHome, "");
            var fnmDir = getEnv("FNM_DIR");
            if (!string.IsNullOrEmpty(fnmDir)) AddVersioned(Path.Combine(fnmDir, "node-versions"), "installation");
            AddVersioned(Path.Combine(appData, "fnm", "node-versions"), "installation");
            AddVersioned(Path.Combine(localAppData, "fnm", "node-versions"), "installation");
            return result;
        }

        Add(Path.Combine(home, ".local", "bin"));
        Add(Path.Combine(home, ".npm-global", "bin"));
        Add(Path.Combine(home, ".claude", "local"));
        Add(Path.Combine(home, ".bun", "bin"));
        Add(Path.Combine(home, ".volta", "bin"));
        Add(Path.Combine(home, ".cargo", "bin"));
        Add(Path.Combine(home, "go", "bin"));
        Add(Path.Combine(home, ".deno", "bin"));
        Add(Path.Combine(home, ".yarn", "bin"));
        Add(Path.Combine(home, ".config", "yarn", "global", "node_modules", ".bin"));
        Add(Path.Combine(home, ".local", "share", "pnpm"));
        Add(Path.Combine(home, "Library", "pnpm"));
        AddMise(Path.Combine(home, ".local", "share", "mise"));
        Add(Path.Combine(home, ".asdf", "shims"));
        var nvmDir = getEnv("NVM_DIR") ?? Path.Combine(home, ".nvm");
        AddVersioned(Path.Combine(nvmDir, "versions", "node"), "bin");
        var unixFnmDir = getEnv("FNM_DIR");
        if (!string.IsNullOrEmpty(unixFnmDir)) AddVersioned(Path.Combine(unixFnmDir, "node-versions"), Path.Combine("installation", "bin"));
        AddVersioned(Path.Combine(home, ".local", "share", "fnm", "node-versions"), Path.Combine("installation", "bin"));
        AddVersioned(Path.Combine(home, "Library", "Application Support", "fnm", "node-versions"), Path.Combine("installation", "bin"));
        Add("/opt/homebrew/bin");
        Add("/home/linuxbrew/.linuxbrew/bin");
        Add("/usr/local/bin");
        Add("/snap/bin");
        return result;
    }

    /// <summary>The same for this machine.</summary>
    public static IReadOnlyList<string> ForThisMachine() => ForThisMachine(environment: null);

    /// <summary>The same for this machine, preferring variables from <paramref name="environment"/> (e.g. a refreshed login shell) over the inherited process environment.</summary>
    public static IReadOnlyList<string> ForThisMachine(IReadOnlyDictionary<string, string>? environment) =>
        Compute(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OperatingSystem.IsWindows(),
            name => environment is not null && environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : Environment.GetEnvironmentVariable(name),
            Directory.Exists,
            directory => Directory.Exists(directory) ? Directory.GetDirectories(directory) : []);

    /// <summary>
    /// Expands <c>~</c>, <c>$VAR</c> and <c>%VAR%</c> in a directory a definition lists. A variable that is not set
    /// leaves the text as it is, which then matches no directory.
    /// </summary>
    public static string Expand(string directory, string home, Func<string, string?> getEnv)
    {
        var text = directory.Trim();
        if (text == "~") return home;
        if (text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            // Split on both separators so the result uses the host's separator only.
            var parts = new List<string> { home };
            parts.AddRange(text[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));
            text = Path.Combine(parts.ToArray());
        }
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%')
            {
                var end = text.IndexOf('%', i + 1);
                if (end > i + 1 && getEnv(text[(i + 1)..end]) is { Length: > 0 } value)
                {
                    sb.Append(value);
                    i = end;
                    continue;
                }
            }
            else if (c == '$')
            {
                var j = i + 1;
                while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++;
                if (j > i + 1 && getEnv(text[(i + 1)..j]) is { Length: > 0 } value)
                {
                    sb.Append(value);
                    i = j - 1;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static void AddEnvDirectory(Action<string?> add, string? root, string subdirectory)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        add(subdirectory.Length == 0 ? root : Path.Combine(root, subdirectory));
    }

    /// <summary>Sort key that puts v22.10.0 after v22.9.0: each number is zero padded.</summary>
    private static string VersionKey(string directory)
    {
        var name = FileNameOf(directory);
        var sb = new System.Text.StringBuilder();
        var digits = 0;
        foreach (var c in name)
        {
            if (char.IsDigit(c))
            {
                digits++;
                sb.Append(c);
                continue;
            }
            if (digits > 0) sb.Insert(sb.Length - digits, new string('0', Math.Max(0, 8 - digits)));
            digits = 0;
            sb.Append(c);
        }
        if (digits > 0) sb.Insert(sb.Length - digits, new string('0', Math.Max(0, 8 - digits)));
        return sb.ToString();
    }

    private static string FileNameOf(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }
}
