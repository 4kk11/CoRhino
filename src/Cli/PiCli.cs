using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CoRhino.Panel;

namespace CoRhino.Cli
{
    /// <summary>
    /// The pi CLI adapter (pi.dev, @earendil-works/pi-coding-agent; verified
    /// against pi 1.10.0). Isolation stance — pi has no --strict-mcp-config, so
    /// it is composed per spawn from three pieces, none of which writes under
    /// ~/.pi:
    /// (1) The bundled CoRhino extension (-e pi-extension/corhino.ts) reads
    ///     this agent's MCP config file (the same per-agent file claude gets
    ///     via --mcp-config) and registers its servers for the session only
    ///     (pi.registerMcpServer). The panel's rhino server is registered as
    ///     "corhino", NOT "rhino": a server that any mcp.json defines takes
    ///     precedence over a registered one of the same name, and (2) below
    ///     turns the user's own entries into file-defined, disabled ones — a
    ///     user-level "rhino" would otherwise shadow the panel's server.
    /// (2) &lt;workspace&gt;/.pi/mcp.json, rewritten per spawn, disables every
    ///     server in the user's ~/.pi/agent/mcp.json (enabled:false overrides —
    ///     the codex approach). Project config is read only for trusted
    ///     projects, hence (3).
    /// (3) -a trusts the workspace for this run. CoRhino owns that dir, and
    ///     opening the panel is the consent (same stance as codex's
    ///     trust_level). Trust also mounts &lt;workspace&gt;/.agents/skills — the
    ///     user skill store link codex already uses. Without -a, pi would
    ///     stop at its interactive trust prompt on every launch.
    /// Servers registered by the user's own pi extensions are NOT covered —
    /// they keep running (weaker isolation, same failure direction as codex's
    /// unparseable names).
    ///
    /// Session identity is pinned at spawn like claude: --session-id creates
    /// the session with that id or reopens it, so fresh and resumed tabs use
    /// the same flag. --session-dir pins the store to pi's own per-cwd default
    /// location so the panel's catalog and pi agree on where it lives even when
    /// the user configured a different sessionDir.
    /// </summary>
    internal sealed class PiCli : IAgentCli
    {
        /// <summary>The name the panel's RhinoMCP server is registered under in pi sessions (see class doc).</summary>
        internal const string RhinoServerName = "corhino";

        public AgentCliKind Kind => AgentCliKind.Pi;
        public string DisplayName => "Pi";
        public string BinaryName => "pi";
        public bool PinsSessionIdAtSpawn => true;

        // pi.dev's official installers (first-listed in pi's quickstart, ahead
        // of npm). Both pin dependencies and support `pi update`.
        public string NativeInstallCommand =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? "irm https://pi.dev/install.ps1 | iex"
                : "curl -fsSL https://pi.dev/install.sh | sh";

        // install.sh links pi into ~/.pi/agent/bin, or one of the user bin
        // dirs already on PATH (~/.local/bin first); install.ps1 writes its
        // shims (pi.cmd) into %USERPROFILE%\.pi\agent\bin.
        public IReadOnlyList<string> WellKnownBinaryPaths
        {
            get
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? new[] { Path.Combine(home, ".pi", "agent", "bin", "pi.cmd") }
                    : new[]
                    {
                        Path.Combine(home, ".pi", "agent", "bin", "pi"),
                        Path.Combine(home, ".local", "bin", "pi"),
                    };
            }
        }

        public bool SupportsSkillsDrawer => true;
        // /reload re-reads skills, extensions, prompts, and context files in
        // place (and re-runs the extension, which re-registers the servers).
        public string? SkillsReloadInput => "/reload";
        public bool UserSkillsViaWorkspaceMount => true;     // <workspace>/.agents/skills via -a
        public bool BundledSkillsViaWorkspaceMount => false; // --skill <cc-plugin/skills>

        // Same derivation as claude: the id is pinned before launch, so a
        // resumed session gets the layer it always had without any index.
        public string? LayerTokenFor(string? sessionId) =>
            sessionId == null ? null : "s-" + sessionId.Substring(0, Math.Min(8, sessionId.Length));

        public IReadOnlyList<string> BuildArgs(SpawnContext ctx)
        {
            // (2) of the class doc — before launch, so pi reads the fresh file.
            Workspace.EnsurePiMcpOverrides();

            var args = new List<string>
            {
                // (3) Trust the CoRhino workspace for this run only (nothing is
                // written to ~/.pi/agent/trust.json).
                "-a",
                "--session-dir", Workspace.PiSessionsDir,
            };

            // (1) The bundled extension: MCP registration + status reporting.
            // A stripped install without it still gets a working pi tab, just
            // without Rhino tools or the status dot — and the extension's own
            // flags must then be left out (pi rejects unknown flags).
            var extension = Workspace.BundledPiExtensionPath;
            if (File.Exists(extension))
            {
                args.Add("-e");
                args.Add(extension);
                args.Add("--corhino-mcp-config");
                args.Add(Workspace.EnsureAgentMcpConfig(ctx.HostPort, ctx.AgentId));
                args.Add("--corhino-status-file");
                args.Add(Workspace.AgentStatusFilePath(ctx.HostPort, ctx.AgentId));
            }
            else
            {
                Log.User($"[CoRhino] pi extension not found at {extension}; the pi tab runs without Rhino tools.");
            }

            // The bundled onboarding skills (save-rhino-skill, ...). The user
            // store arrives through the trusted workspace link instead.
            var bundledSkills = Workspace.BundledSkillsDir;
            if (Directory.Exists(bundledSkills))
            {
                args.Add("--skill");
                args.Add(bundledSkills);
            }

            if (ctx.SessionId != null)
            {
                // Creates the session with this id on first launch, reopens it
                // afterwards — fresh and resumed tabs share the flag.
                args.Add("--session-id");
                args.Add(ctx.SessionId);
                args.Add("--append-system-prompt");
                args.Add(L10n.T(
                    $"このセッションの担当 Rhino レイヤは `{ctx.LayerToken}` です。" +
                    "オブジェクトの作成・変更・削除はこのレイヤ配下のみで行ってください" +
                    "（詳細は AGENTS.md の「並列エージェントのルール」）。" +
                    $"\nこのセッションでは RhinoMCP サーバは `{RhinoServerName}` という名前で登録されています" +
                    $"（ツール名は `mcp__{RhinoServerName}__<tool>`）。AGENTS.md の `rhino` MCP サーバはこれを指します。" +
                    $"\nあなたの agentId は `{ctx.AgentId}`、パネルポートは `{ctx.HostPort}` です。" +
                    $"エージェントオーケストレーション（子エージェントのタブ作成・指示・回収）のコマンド置き場は " +
                    $"`{Workspace.CommandsDir}`、タブ一覧マニフェストは `{Workspace.TabsManifestPath(ctx.HostPort)}` です。" +
                    "使い方は orchestrate-agents スキルを参照してください。",
                    $"This session's assigned Rhino layer is `{ctx.LayerToken}`. " +
                    "Create, modify, and delete objects only under this layer " +
                    "(see the parallel-agent rules in AGENTS.md)." +
                    $"\nIn this session the RhinoMCP server is registered as `{RhinoServerName}` " +
                    $"(tools are named `mcp__{RhinoServerName}__<tool>`); it is the `rhino` MCP server AGENTS.md refers to." +
                    $"\nYour agentId is `{ctx.AgentId}` and your panel port is `{ctx.HostPort}`. " +
                    $"The agent-orchestration command drop-box is `{Workspace.CommandsDir}` and the " +
                    $"live-tab manifest is `{Workspace.TabsManifestPath(ctx.HostPort)}`; " +
                    "see the orchestrate-agents skill for usage."));
            }

            return args;
        }

        // Identity is fixed at spawn time (--session-id); nothing to discover.
        public Task<string?> DiscoverSessionIdAsync(SpawnContext ctx, CancellationToken ct) =>
            Task.FromResult(ctx.SessionId);
    }
}
