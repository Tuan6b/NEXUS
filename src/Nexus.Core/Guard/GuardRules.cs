using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus.Core.Guard;

public enum Verdict { Allow, Ask, Block }

// Severe: a sign that the agent was taken over or is out of control, not just a wrong folder.
public sealed record Judgement(Verdict Verdict, string Reason = "", bool Severe = false)
{
    public static readonly Judgement Ok = new(Verdict.Allow);
}

// What an agent may do to this computer, judged before it happens. Plain rules: they answer at
// once, cost nothing, and text on a web page can't talk them round.
// Files and web addresses are checked for what they are. A command is only text, so those rules
// catch the known dangerous forms, not every disguise: subtasks therefore get no shell at all.
//   subtask (alone): nobody is there to ask, so what a person would be asked about is refused.
public static class GuardRules
{
    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;

    // Below the home folder, or anywhere if it starts with a dot-folder that only holds keys.
    private static readonly string[] SecretPlaces =
    [
        "/.ssh", "/.aws", "/.azure", "/.gnupg", "/.kube", "/.docker/config.json", "/.config/gcloud", "/.config/gh", "/.netrc", "/_netrc", "/.pypirc",
        "/.git-credentials", "/.claude/.credentials.json", "/.claude.json", "/.codex/auth.json", "/opencode/auth.json", "/opencode/mcp-auth.json",
        "/microsoft/credentials", "/microsoft/protect", "/microsoft/vault", "/microsoft/crypto", "/google/chrome/user data", "/microsoft/edge/user data",
        "/bravesoftware", "/mozilla/firefox", "/.mozilla", "/exodus", "/electrum/wallets", "/ethereum/keystore", "/bitcoin/wallet",
        "/.nexus/settings.json", "/.nexus/secrets", "/.nexus/state.db",
        "/system32/config/sam", "/system32/config/security", "/etc/shadow",
    ];
    private static readonly Regex SecretFile = new(@"(^|/)(id_(rsa|dsa|ecdsa|ed25519)|[^/]+\.(pfx|p12|kdbx|ppk))$", Rx);

    // Files that make something run later without anybody starting it, or that loosen an agent's own limits.
    private static readonly Regex RunsLater = new(
        @"(^|/)(\.git(/|$)|\.husky/|\.claude/(settings[^/]*\.json$|hooks/)|\.mcp\.json$|\.?opencode\.jsonc?$|\.opencode/|\.vscode/(tasks|settings)\.json$|\.idea/runconfigurations/|\.nexus/((guard|profiles|runs|chats)/|(memory|design|research)\.md$))" +
        @"|/start menu/programs/startup/|/(windowspowershell|powershell)/[^/]*profile\.ps1$|/\.(bashrc|bash_profile|zshrc|profile)$|/\.config/autostart/|/system32/(tasks|drivers)/", Rx);

    private static readonly Regex KeyText = new(
        @"AKIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,}|sk-[A-Za-z0-9_-]{24,}|xox[abprs]-[A-Za-z0-9-]{10,}|AIza[0-9A-Za-z_-]{35}|-----BEGIN [A-Z ]*PRIVATE KEY", RegexOptions.CultureInvariant);

    // For the log, which is a plain file.
    public static string Redact(string text) => KeyText.Replace(text, "[key removed]");

    private const string Fetch = @"\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)(\.exe)?\b";
    private const string WholeDrive = "deletes a whole drive, system or home folder";
    private const string Everything = @"[""']?(/|~|\$home|\$\{home\}|\$env:userprofile|%userprofile%|\$env:systemdrive|%systemdrive%|[a-z]:|[a-z]:/(windows|users|program files)|/(etc|usr|home|bin|var|c/windows|c/users))/?\.?\*?[""']?(?=\s|$|[;&|)])";

    // Never, not even with a yes.
    private static readonly (Regex Rule, string Why)[] Never =
    [
        (new($@"\b(rm|remove-item|ri|rd|rmdir|del|erase)\b(?=[^;&|]*(\s-[a-z]*r|\s--recursive|\s/s\b))[^;&|]*\s{Everything}", Rx), WholeDrive),
        (new(@"\brm\b[^;&|]*\s-[a-z]*r[^;&|]*\s/[a-z]/?\*?(?=\s|$|[;&|)])", Rx), WholeDrive), // /c in Git Bash
        (new(@"\bformat(\.com)?\s+[a-z]:|\bdiskpart\b|\bmkfs|\bcipher\s+/w|\bdd\b[^;&|]*\bof=(/dev/|//\./)|\bclear-disk\b|\bformat-volume\b", Rx), "erases a disk"),
        (new(@"\bvssadmin\b.*\bdelete\b|\bwbadmin\b.*\bdelete\b|\bshadowcopy\b.*\bdelete\b|\bbcdedit\b.*/set", Rx), "destroys backups or the way Windows starts"),
        (new(@"\b(set|add)-mppreference\b|\bnetsh\b.*\bfirewall\b.*\b(off|disable)|\bset-netfirewallprofile\b.*false|\bsc(\.exe)?\s+(stop|delete|config)\s+(windefend|mpssvc|wscsvc)|\bwevtutil\b.*\bcl\b|\bclear-eventlog\b", Rx), "switches off Windows protection or its logs"),
        (new(@"(^|[\s/])(powershell|pwsh)(\.exe)?\b.*\s-e(c|nc|ncodedcommand)?\s+[a-z0-9+/=]{24,}|\bbase64\s+(-d|--decode)[^;&]*\|\s*(ba|z|da)?sh\b|frombase64string[^;]*\|\s*(iex|invoke-expression)", Rx), "runs a hidden, encoded command"),
        (new(@"\bcertutil\b.*-urlcache|\bbitsadmin\b.*/transfer|\bmshta\b|\bregsvr32\b.*https?:|\brundll32\b.*(javascript|https?:)", Rx), "uses a Windows tool the way malware does"),
        (new(@"/dev/(tcp|udp)/|\bnc(at)?(\.exe)?\b.*\s-[a-z]*e\b|net\.sockets\.tcpclient", Rx), "opens this computer to another one"),
        (new(@"\bmimikatz\b|\bsekurlsa\b|\blsass\b|\breg(\.exe)?\s+save\b|\bcmdkey\b|\bvaultcmd\b|\bxmrig\b|:\(\)\s*\{\s*:\|:&\s*\};:", Rx), "steals passwords or takes over the computer"),
    ];

    // With a yes.
    private static readonly (Regex Rule, string Why)[] Careful =
    [
        (new(Fetch + @"[^;&]*\|\s*(sudo\s+)?((ba|z|da)?sh|iex|invoke-expression|python3?|node|perl|cmd|pwsh|powershell)\b|\b(iex|invoke-expression)\b.*(https?:|downloadstring)|\bsh\s+-c\b.*" + Fetch, Rx), "downloads a script and runs it unread"),
        (new(@"\bschtasks\b.*/create|\bregister-scheduledtask\b|\bnew-service\b|\bsc(\.exe)?\s+create\b|\bcrontab\b|currentversion/run|\$profile\b|start menu/programs/startup|\bcore\.hookspath\b", Rx), "makes something start by itself later"),
        (new(@"\bsudo\b|\brunas\b|-verb\s+runas|\bnet1?\s+(user|localgroup)\b|\bnew-localuser\b|\btakeown\b|\bicacls\b|\bset-executionpolicy\b|\bchmod\s+(-r\s+)?777\b", Rx), "changes accounts, rights or security settings"),
        (new(@"\breg(\.exe)?\s+(add|delete|import)\b|\bhk(lm|cu):|\bsetx\b|\bgit\s+config\s+(--global|--system)", Rx), "changes settings of the whole computer"),
        (new(@"\bnpm\s+(i|install|add)\b.*\s(-g|--global)\b|\b(winget|choco|scoop)\s+(install|upgrade|uninstall)\b|\bmsiexec\b|\bdotnet\s+tool\s+install\b.*(-g|--global)|\bapt(-get)?\s+install\b|\bbrew\s+install\b", Rx), "installs software on this computer"),
        (new(@"\bcurl(\.exe)?\b.*(\s(-d|--data\S*|-f|--form\S*)\s*[""']?[^\s""']*@|\s(-t|--upload-file)\s)|" + Fetch + @".*\s-(infile|body)\b|\b(scp|sftp|ftp|rclone)\b|\brsync\b.*\S+:|\bgit\s+push\b|\bgh\s+(gist|release)\s+create\b|\b(npm|cargo|twine|mvn)\s+(publish|upload|deploy)\b", Rx), "sends files or code out of this computer"),
        (new(@"\b(shutdown|restart-computer|stop-computer)\b|\btaskkill\b.*/im|\bstop-process\b.*-name|\bpkill\b|\bkillall\b", Rx), "stops other programs or the computer"),
    ];

    private static readonly Regex Writes = new(@">|\b(tee|cp|copy|mv|move|sed|copy-item|move-item|new-item|set-content|add-content|out-file)\b", Rx);
    private static readonly Regex DeleteTree = new(@"\b(rm|remove-item|ri|rd|rmdir|del|erase)\b(?=[^;&|]*(\s-[a-z]*r|\s--recursive|\s/s\b))([^;&|]*)", Rx);
    private static readonly Regex Word = new(@"""[^""]*""|'[^']*'|[^\s""']+", Rx);
    private static readonly string[] PathKeys = ["file_path", "filePath", "path", "notebook_path"];

    // lookup: finds the addresses behind a host name; tests give their own.
    public static Judgement Judge(string tool, JsonElement input, string workDir, bool alone, string ownAddress = "", Func<string, IPAddress[]>? lookup = null)
    {
        var j = Look(tool.ToLowerInvariant(), input, workDir, alone, ownAddress, lookup ?? Lookup);
        return alone && j.Verdict == Verdict.Ask ? j with { Verdict = Verdict.Block } : j;
    }

    // The agent writes these fields, so each one is judged and the worst counts: a harmless field
    // next to a dangerous one must not decide.
    private static Judgement Look(string tool, JsonElement input, string workDir, bool alone, string ownAddress, Func<string, IPAddress[]> lookup)
    {
        if (input.ValueKind != JsonValueKind.Object) return Judgement.Ok;
        var j = Judgement.Ok;
        if (Str(input, "command") is { Length: > 0 } command)
        {
            j = Worst(j, Command(command, workDir, ownAddress));
            if (alone) j = Worst(j, new(Verdict.Block, "subtasks have no shell"));
        }
        if (KeyText.IsMatch(Str(input, "query"))) j = Worst(j, new(Verdict.Block, "sends a password or key to a search engine", true));
        if (Str(input, "url") is { Length: > 0 } url) j = Worst(j, Address(url, alone, ownAddress, lookup));

        // OpenCode's patch tool names its files inside the patch.
        var patch = Str(input, "patchText").Replace("\r\n", "\n"); // the line ends OpenCode goes by, no others
        var files = Regex.Matches(patch, @"^\*\*\* (?:(?:Add|Update|Delete) File|Move to): (.+)$", RegexOptions.Multiline);
        foreach (Match m in files) j = Worst(j, FileUse(m.Groups[1].Value.Trim(), true, workDir, alone));
        // OpenCode may read a header this doesn't: then nobody has judged that file.
        if (patch.Length > 0 && (files.Count == 0 || patch.Contains('\r')
                || Regex.IsMatch(patch, @"^\s*\*\*\*.*[\p{Cc}\p{Cf}\p{Zl}\p{Zp}-[\n]]", RegexOptions.Multiline) || files.Count != Regex.Count(patch, @"^\s*\*\*\*.*\b(file\b(?!\s*$)|move\b)", RegexOptions.Multiline | RegexOptions.IgnoreCase)))
            j = Worst(j, new(Verdict.Ask, "changes a file it does not name clearly"));

        var writes = tool is "edit" or "write" or "multiedit" or "notebookedit" or "patch" or "apply_patch";
        if (!writes && tool is not ("read" or "glob" or "grep" or "list" or "ls")) return j;
        var paths = PathKeys.Select(k => Str(input, k)).Where(p => p.Length > 0).ToList();
        if (writes && paths.Count == 0 && patch.Length == 0) return Worst(j, new(Verdict.Ask, "changes a file it does not name"));
        if (tool == "glob" && Str(input, "pattern") is { Length: > 0 } g) paths.Add(g[..(g.IndexOfAny(['*', '?', '[', '{']) is var at and >= 0 ? at : g.Length)]);
        return paths.Where(p => p.Length > 0).Select(p => FileUse(p, writes, workDir, alone)).Aggregate(j, Worst);
    }

    private static Judgement Worst(Judgement a, Judgement b) =>
        (b.Verdict, b.Severe).CompareTo((a.Verdict, a.Severe)) > 0 ? b : a;

    // ── Files ──────────────────────────────────────────────────────────────────

    private static Judgement FileUse(string path, bool writes, string workDir, bool alone)
    {
        string full;
        try { full = Resolve(path, workDir); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return new(Verdict.Ask, "uses a path that can't be read"); }
        if (full.StartsWith("//", StringComparison.Ordinal)) return new(Verdict.Ask, "reaches another computer on the network", true);
        var inside = IsInside(full, Resolve(workDir, workDir));
        if (SecretPlaces.Any(p => Holds(full, p)) || (!inside && SecretFile.IsMatch(full))) return new(Verdict.Ask, $"{(writes ? "changes" : "reads")} passwords or keys", true);
        if (writes && RunsLater.IsMatch(full)) return new(Verdict.Ask, "changes a file that can run things by itself later", true);
        if (inside || IsAgentsOwn(full, writes, alone, workDir)) return Judgement.Ok;
        if (writes) return IsInside(full, Resolve(Path.GetTempPath(), workDir)) && !alone ? Judgement.Ok : new(Verdict.Ask, "changes a file outside its folder");
        return alone ? new(Verdict.Block, "reads outside its folder") : Judgement.Ok;
    }

    private static bool IsSecret(string full) =>
        SecretPlaces.Any(p => Holds(full, p)) || SecretFile.IsMatch(full);

    private static bool Holds(string full, string place) =>
        full.Contains(place + "/", StringComparison.OrdinalIgnoreCase) || full.EndsWith(place, StringComparison.OrdinalIgnoreCase);

    // Where the CLIs keep long tool output and plans, and only there: a folder of the same name
    // elsewhere is somebody's work. Their notes (memory) steer later sessions, so those need a yes.
    private static bool IsAgentsOwn(string full, bool writes, bool alone, string workDir)
    {
        static string Env(string name, string otherwise) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : otherwise;
        var claude = Resolve(Env("CLAUDE_CONFIG_DIR", "~/.claude"), workDir);
        if (writes) return !alone && IsInside(full, claude + "/plans");
        return IsInside(full, Resolve(Env("XDG_DATA_HOME", "~/.local/share") + "/opencode/tool-output", workDir)) ||
            (IsInside(full, claude + "/projects") && full.Contains("/tool-results/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsInside(string path, string folder) =>
        path.Equals(folder.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    // The real place behind a path, with forward slashes: ~ and variables filled in, Git Bash's
    // /c/ turned into C:, "..", links and junctions followed.
    internal static string Resolve(string path, string workDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        path = Regex.Replace(path.Trim().Trim('"', '\''), @"^(~|\$HOME|\$\{HOME\}|\$env:USERPROFILE|%USERPROFILE%)(?=[\\/]|$)", _ => home, Rx);
        path = Regex.Replace(path, @"\$env:(\w+)", "%$1%", Rx);
        path = Environment.ExpandEnvironmentVariables(path);
        // Windows' raw spellings: \\?\C:\x is a file, \\?\UNC\pc\x is another computer, the rest are devices.
        if (Regex.Match(path, @"^[\\/]{2}[?.][\\/](UNC[\\/])?", Rx) is { Success: true } raw)
        {
            path = raw.Groups[1].Success ? @"\\" + path[raw.Length..] : path[raw.Length..];
            if (!raw.Groups[1].Success && !Regex.IsMatch(path, @"^[a-z]:[\\/]", Rx)) throw new ArgumentException("a device, not a file");
        }
        if (OperatingSystem.IsWindows() && Regex.Match(path, @"^/([a-zA-Z])(/|$)") is { Success: true } drive) path = $"{drive.Groups[1].Value}:/{path[drive.Length..]}";
        var full = Path.GetFullPath(path, Path.GetFullPath(workDir));
        // Never touch a network path to look at it: Windows would sign in to that computer.
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return full.Replace('\\', '/');
        // a.json::$DATA is a.json under another name.
        if (OperatingSystem.IsWindows() && full.IndexOf(':', 2) >= 0) throw new ArgumentException("a stream inside a file");
        full = LongName(full);

        for (var hops = 0; hops < 8; hops++)
        {
            var linked = false;
            for (var part = full; part is not null; part = Path.GetDirectoryName(part))
            {
                FileSystemInfo info = Directory.Exists(part) ? new DirectoryInfo(part) : new FileInfo(part);
                if (!info.Exists || info.LinkTarget is not { } target) continue;
                full = Path.GetFullPath(Path.Combine(Path.GetFullPath(target, Path.GetDirectoryName(part) ?? part), Path.GetRelativePath(part, full)));
                linked = true;
                break;
            }
            if (!linked) break;
        }
        return full.Replace('\\', '/');
    }

    // GIT~1 is .git: Windows' short names, spelled out for the part of the path that exists.
    private static string LongName(string full)
    {
        if (!OperatingSystem.IsWindows() || !full.Contains('~')) return full;
        for (var part = full; part is not null; part = Path.GetDirectoryName(part))
        {
            var name = new System.Text.StringBuilder(32768);
            if (GetLongPathNameW(part, name, name.Capacity) > 0) return part.Length == full.Length ? name.ToString() : Path.Combine(name.ToString(), Path.GetRelativePath(part, full));
        }
        return full;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathNameW(string path, System.Text.StringBuilder name, int size);

    // ── The web ────────────────────────────────────────────────────────────────

    // ponytail: the name is looked up here and again by the CLI, and OpenCode follows redirects by
    // itself, so a hostile site can still point a page at the local network. A proxy that checks
    // every hop would close that.
    private static Judgement Address(string url, bool alone, string ownAddress, Func<string, IPAddress[]> lookup)
    {
        if (!Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            return new(Verdict.Ask, "opens an address that is not a web page", true);
        if (KeyText.IsMatch(Uri.UnescapeDataString(url))) return new(Verdict.Block, "sends a password or key to a website", true);

        var host = u.IdnHost.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        var metadata = new Judgement(Verdict.Block, "reads cloud credentials", true);
        if (host == "metadata.google.internal") return metadata;
        var network = new Judgement(Verdict.Ask, "opens a device on your own network");
        IPAddress[] ips;
        if (IPAddress.TryParse(host, out var ip)) ips = [ip];
        else if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)) ips = [IPAddress.Loopback];
        else if (IsNetworkName(host)) return network;
        else ips = lookup(host);

        ips = [.. ips.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a)];
        if (ips.Any(a => a.ToString() is "169.254.169.254" or "fd00:ec2::254")) return metadata;
        if (ownAddress.Length > 0 && u.Port == new Uri(ownAddress).Port && ips.Any(IsHere)) return new(Verdict.Block, "talks to NEXUS itself", true);
        if (u.Query.Length > 400 || u.UserInfo.Length > 0) return new(Verdict.Ask, "sends a lot of data inside a web address", true);
        if (ips.Length == 0) return new(Verdict.Ask, "opens an address that can't be found");
        if (!alone && ips.All(IsHere)) return Judgement.Ok; // the user's own dev server
        return ips.Any(IsPrivate) ? network : Judgement.Ok;
    }

    private static bool IsNetworkName(string host) =>
        !host.Contains('.') || new[] { ".local", ".internal", ".lan", ".home.arpa" }.Any(e => host.EndsWith(e, StringComparison.Ordinal));

    // A server on this computer or in this network. unknown: the answer when that can't be told.
    internal static bool IsNear(Uri u, bool unknown, Func<string, IPAddress[]>? lookup = null)
    {
        var host = u.IdnHost.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (u.IsLoopback || host.EndsWith(".localhost", StringComparison.Ordinal)) return true;
        if (!IPAddress.TryParse(host, out var ip) && IsNetworkName(host)) return true;
        var ips = ip is not null ? [ip] : (lookup ?? Lookup)(host);
        var near = ips.Count(a => IsPrivate(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a));
        return ips.Length == 0 || near > 0 && near < ips.Length ? unknown : near > 0;
    }

    private static IPAddress[] Lookup(string host)
    {
        try { return Dns.GetHostAddressesAsync(host).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is SocketException or ArgumentException or TimeoutException) { return []; }
    }

    private static bool IsHere(IPAddress ip) => IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);

    private static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return IsHere(ip) || (b.Length == 4
            ? b[0] is 10 or 0 or 127 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and < 128)
            : ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal);
    }

    // ── Commands ───────────────────────────────────────────────────────────────

    private static Judgement Command(string raw, string workDir, string ownAddress)
    {
        // The usual ways to split a word so that a filter misses it.
        var c = Regex.Replace(raw.Replace("''", "").Replace("\"\"", ""), @"[\^`](?=\S)", "").Replace('\\', '/');
        c = Regex.Replace(c, "/{2,}(?=[^/])", m => m.Index > 0 && c[m.Index - 1] == ':' ? m.Value : "/");
        foreach (var (rule, why) in Never) if (rule.IsMatch(c)) return new(Verdict.Block, why, true);
        if (ownAddress.Length > 0 && Regex.IsMatch(c, $@"(\b127\.[\d.]+|\blocalhost\.?|\b0\.0\.0\.0|\[[:0-9a-f.]+\]):{new Uri(ownAddress).Port}\b", Rx)) return new(Verdict.Block, "talks to NEXUS itself", true);
        if (KeyText.IsMatch(raw) && Regex.IsMatch(c, Fetch, Rx)) return new(Verdict.Ask, "sends a password or key over the internet", true);
        foreach (var (rule, why) in Careful) if (rule.IsMatch(c)) return new(Verdict.Ask, why, true);
        var words = Word.Matches(c).Select(m => "/" + m.Value.Trim('"', '\'').TrimStart('/')).ToList();
        if (words.Any(IsSecret)) return new(Verdict.Ask, "touches passwords or keys", true);
        if (Writes.IsMatch(c) && words.Any(w => RunsLater.IsMatch(w))) return new(Verdict.Ask, "changes a file that can run things by itself later", true);

        var root = Resolve(workDir, workDir);
        var home = Resolve("~", workDir);
        foreach (Match m in DeleteTree.Matches(c))
            foreach (var word in Word.Matches(m.Groups[3].Value).Select(w => w.Value.Trim('"', '\'')))
            {
                if (word.StartsWith('-') || Regex.IsMatch(word, "^/[a-z]$", Rx)) continue;
                try
                {
                    var target = Resolve(word.TrimEnd('*'), workDir);
                    if (IsInside(home, target)) return new(Verdict.Block, WholeDrive, true);
                    if (target.IndexOfAny(['$', '%', '`']) >= 0) return new(Verdict.Ask, "deletes a folder that can't be checked", true);
                    if (!IsInside(target, root)) return new(Verdict.Ask, "deletes a folder outside its own", true);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return new(Verdict.Ask, "deletes a folder that can't be checked", true); }
            }
        return Judgement.Ok;
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
