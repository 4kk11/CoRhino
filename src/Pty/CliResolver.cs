using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using CoRhino.Cli;

namespace CoRhino.Pty
{
    /// <summary>
    /// Resolves an agent CLI to something spawnable, plus the login shell's
    /// PATH. Resolved fresh on every call — spawns always see the current PATH
    /// state (a CLI installed or moved while Rhino runs is picked up by the
    /// next spawn). Callers needing repeated availability info (the tab-bar's
    /// CLI menu) probe once on a background thread and hold the result
    /// themselves.
    ///
    /// The result is an app path PLUS prefix args, not just a path: on Windows
    /// an npm .cmd shim may resolve to `node.exe &lt;pkg&gt;/bin/tool.js`, which no
    /// single path can express. Callers must prepend <c>prefixArgs</c> to the
    /// CLI's own args wherever they spawn <c>cliPath</c>.
    /// </summary>
    internal static class CliResolver
    {
        public static (string? cliPath, string[] prefixArgs, string? loginPath) Resolve(IAgentCli cli)
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? ResolveWindows(cli)
                : ResolveUnix(cli);
        }

        static (string?, string[], string?) ResolveUnix(IAgentCli cli)
        {
            // The probes run in the USER's login shell, not a fixed /bin/bash:
            // a GUI-launched Rhino (Dock / Finder / `open`) inherits launchd's
            // bare PATH, and the user's PATH lines live in THEIR shell's
            // profile — ~/.zprofile on the default macOS zsh, which bash -l
            // never reads. With bash, only CLIs that happen to sit at a
            // well-known path resolved (claude at ~/.local/bin); Homebrew's
            // codex and volta's pi greyed out.
            string? cliPath = LastLine(RunLoginShell($"command -v {cli.BinaryName} || which {cli.BinaryName}"));
            // `command -v` prints an alias / function definition or a bare
            // name for non-file commands — only an existing absolute path is
            // spawnable.
            if (cliPath != null && !(Path.IsPathRooted(cliPath) && File.Exists(cliPath))) cliPath = null;
            // printenv, not echo "$PATH": fish expands a quoted list variable
            // space-joined.
            string? loginPath = LastLine(RunLoginShell("printenv PATH"));
            // The official native installers drop the binary into a well-known
            // dir (~/.local/bin) and write their PATH line to the user's shell
            // profile. A login shell normally sees it; the well-known probe
            // still covers profiles that only set PATH for interactive shells.
            cliPath ??= cli.WellKnownBinaryPaths.FirstOrDefault(File.Exists);
            return (cliPath, Array.Empty<string>(), loginPath);
        }

        /// <summary>
        /// The user's login shell: $SHELL when it names an existing file (a
        /// terminal-launched Rhino), else the account's UserShell from the
        /// directory service (a GUI-launched Rhino may have no $SHELL), else
        /// zsh (the macOS default) or bash. Resolved once per process.
        /// </summary>
        public static string LoginShell => LoginShellLazy.Value;

        static readonly Lazy<string> LoginShellLazy = new(() =>
        {
            var env = Environment.GetEnvironmentVariable("SHELL");
            if (!string.IsNullOrEmpty(env) && Path.IsPathRooted(env) && File.Exists(env)) return env;
            try
            {
                var psi = new ProcessStartInfo("/usr/bin/dscl")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(".");
                psi.ArgumentList.Add("-read");
                psi.ArgumentList.Add("/Users/" + Environment.UserName);
                psi.ArgumentList.Add("UserShell");
                var output = RunCaptured(psi, 3000);
                // "UserShell: /bin/zsh"
                var shell = output?.Split(':', 2).ElementAtOrDefault(1)?.Trim();
                if (!string.IsNullOrEmpty(shell) && Path.IsPathRooted(shell) && File.Exists(shell)) return shell!;
            }
            catch
            {
                // fall through to the defaults
            }
            return File.Exists("/bin/zsh") ? "/bin/zsh" : "/bin/bash";
        });

        // Profiles may print banners before the probe's own output — the
        // answer is the last non-empty line.
        static string? LastLine(string? output) =>
            output?.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);

        static (string?, string[], string?) ResolveWindows(IAgentCli cli)
        {
            string? cliPath = null;
            var prefixArgs = Array.Empty<string>();
            var lines = WhereExe(cli.BinaryName);

            // Prefer paths that CreateProcess can launch directly (.exe).
            // Then .cmd/.bat (must be wrapped via cmd.exe by the caller).
            // Avoid extensionless shell-shim scripts (e.g. fnm/npm sh shims) — they fail with "not a valid Win32 application".
            cliPath =
                lines.FirstOrDefault(l => l.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ?? lines.FirstOrDefault(l => l.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                ?? lines.FirstOrDefault(l => l.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                ?? lines.FirstOrDefault();

            // npm/yarn-style .cmd shims forward to a .exe sibling or to
            // `node.exe <script.js>`. Resolving the real target lets us bypass
            // cmd.exe — going through cmd.exe interferes with ConPTY passthrough
            // of ANSI control sequences, breaking TUIs like Ink that rely on
            // efficient cursor-positioned redraws (claude flickers/duplicates
            // banner without this), and its `/c` re-parsing mangles args that
            // contain quotes (codex's TOML -c overrides).
            if (cliPath != null && cliPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                var direct = ResolveCmdShim(cliPath);
                if (direct != null) (cliPath, prefixArgs) = direct.Value;
            }

            // Same well-known fallback as unix, and MORE load-bearing here: the
            // Windows installers register their bin dir on the REGISTRY user
            // PATH, which this already-running process never sees — where.exe
            // above stays blind to a fresh install until Rhino restarts.
            cliPath ??= cli.WellKnownBinaryPaths.FirstOrDefault(File.Exists);

            var loginPath = Environment.GetEnvironmentVariable("PATH");
            return (cliPath, prefixArgs, loginPath);
        }

        static List<string> WhereExe(string name)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "where.exe",
                    Arguments = name,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi);
                if (proc == null) return new List<string>();
                var stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(3000);
                return stdout
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l))
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        /// <summary>
        /// Resolve an npm-style .cmd shim to what it actually runs. Two shapes
        /// exist in the wild:
        ///
        ///   direct-exe:  "%dp0%\node_modules\&lt;pkg&gt;\bin\tool.exe" %*      (claude)
        ///   node-script: IF EXIST "%dp0%\node.exe" (SET "_prog=%dp0%\node.exe") …
        ///                "%_prog%" "%dp0%\node_modules\&lt;pkg&gt;\bin\tool.js" %*   (codex)
        ///
        /// The direct-exe shape resolves to the exe itself. The node-script shape
        /// resolves to node.exe + the script as a prefix arg — node.exe alone
        /// must NEVER be the answer: node.exe is quoted in the shim (that IF
        /// EXIST probe) but launching it bare drops the script and hands the
        /// tool's args to a naked node, which exits instantly (this is exactly
        /// how codex tabs died on Windows). Null when neither shape matches —
        /// the caller keeps the .cmd and wraps it via cmd.exe.
        /// </summary>
        static (string app, string[] prefixArgs)? ResolveCmdShim(string cmdPath)
        {
            try
            {
                var content = File.ReadAllText(cmdPath);

                // direct-exe shape: the first quoted .exe that is not node.exe.
                foreach (Match m in Regex.Matches(content, "\"([^\"]+\\.exe)\"", RegexOptions.IgnoreCase))
                {
                    var exe = ExpandDp0(m.Groups[1].Value, cmdPath);
                    if (Path.GetFileName(exe).Equals("node.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(exe)) return (exe, Array.Empty<string>());
                }

                // node-script shape: the first quoted node script.
                var js = Regex.Match(content, "\"([^\"]+\\.[cm]?js)\"", RegexOptions.IgnoreCase);
                if (js.Success)
                {
                    var script = ExpandDp0(js.Groups[1].Value, cmdPath);
                    if (File.Exists(script))
                    {
                        var node = FindNodeFor(cmdPath);
                        if (node != null) return (node, new[] { script });
                    }
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        // The node.exe a shim's script should run under: the shim's own dir
        // first (fnm/volta co-locate node.exe with the shims — and it's the
        // version the user aliased), then PATH.
        static string? FindNodeFor(string cmdPath)
        {
            var sibling = Path.Combine(Path.GetDirectoryName(cmdPath) ?? "", "node.exe");
            if (File.Exists(sibling)) return sibling;
            return WhereExe("node")
                .FirstOrDefault(l => l.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        }

        // Expand the shim's %~dp0 / %dp0% (the shim's own directory) in a quoted
        // path and normalize doubled backslashes.
        static string ExpandDp0(string raw, string cmdPath)
        {
            var dp0 = Path.GetDirectoryName(cmdPath) ?? "";
            if (!dp0.EndsWith("\\")) dp0 += "\\";
            var expanded = raw
                .Replace("%~dp0", dp0, StringComparison.OrdinalIgnoreCase)
                .Replace("%dp0%", dp0, StringComparison.OrdinalIgnoreCase);
            while (expanded.Contains("\\\\")) expanded = expanded.Replace("\\\\", "\\");
            return expanded;
        }

        static string? RunLoginShell(string command)
        {
            try
            {
                var psi = new ProcessStartInfo(LoginShell)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-lc");
                psi.ArgumentList.Add(command);
                return RunCaptured(psi, 5000);
            }
            catch
            {
                return null;
            }
        }

        // Run to completion with a deadline (a profile that blocks must not
        // hang the probe forever); stderr is drained so a chatty profile
        // can't fill the pipe and stall the child. Null on timeout / no output.
        static string? RunCaptured(ProcessStartInfo psi, int timeoutMs)
        {
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                Log.Write($"[CoRhino] {psi.FileName} probe timed out after {timeoutMs} ms.");
                return null;
            }
            var text = stdout.Result.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
    }
}
