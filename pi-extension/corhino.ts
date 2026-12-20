/**
 * CoRhino's pi extension — loaded into every pi tab via `-e` (see src/Cli/PiCli.cs).
 *
 * 1. MCP: reads this agent's MCP config (the same per-agent file claude gets via
 *    --mcp-config: `{ "mcpServers": { "rhino": {...}, ...extraMcpServers } }`)
 *    and registers each server for this session only. Nothing is written to
 *    ~/.pi. The panel's "rhino" server is registered as "corhino": a server that
 *    any mcp.json defines wins over a registered one of the same name, and the
 *    workspace's .pi/mcp.json turns the user's own servers into file-defined,
 *    disabled entries — a user-level "rhino" would otherwise shadow ours.
 *    Its tools are exposed directly (not via codemode): they are the panel's
 *    whole point and the set is small.
 * 2. Status: writes busy / waiting / idle (and "ready" once the session is up)
 *    into this agent's status file, which the panel watches to drive the tab
 *    indicator — the pi counterpart of the claude/codex status hooks.
 *
 * pi loads this .ts directly; there is no build step.
 */
import { readFileSync, writeFileSync } from "node:fs";
import type { ExtensionAPI } from "@earendil-works/pi-coding-agent";

const RHINO_SERVER = "corhino";

export default function corhino(pi: ExtensionAPI) {
	pi.registerFlag("corhino-mcp-config", {
		description: "CoRhino: per-agent MCP config file to register for this session",
		type: "string",
	});
	pi.registerFlag("corhino-status-file", {
		description: "CoRhino: file the panel watches for this agent's busy/waiting/idle state",
		type: "string",
	});

	// Flag values are only available once the session starts.
	let statusFile: string | undefined;
	const setStatus = (state: "ready" | "busy" | "waiting" | "idle") => {
		if (!statusFile) return;
		try {
			writeFileSync(statusFile, state);
		} catch {
			// The panel may have removed the file (tab teardown); nothing to report to.
		}
	};

	pi.on("session_start", async (event, ctx) => {
		const status = pi.getFlag("corhino-status-file");
		statusFile = typeof status === "string" && status.length > 0 ? status : undefined;

		const configPath = pi.getFlag("corhino-mcp-config");
		if (typeof configPath === "string" && configPath.length > 0) {
			registerServers(pi, configPath, (message) => ctx.ui.notify(message, "error"));
		}

		// "ready" tells the panel the TUI accepts input (it shows as idle);
		// reload / new / resume / fork just settle back to idle.
		setStatus(event.reason === "startup" ? "ready" : "idle");
	});

	pi.on("agent_start", async () => setStatus("busy"));
	pi.on("tool_execution_start", async () => setStatus("busy"));
	// pi itself never asks before a tool call; "waiting" comes from extension
	// dialogs (confirm / select / input / custom screens).
	pi.on("ui_prompt_start", async () => setStatus("waiting"));
	pi.on("ui_prompt_end", async (_event, ctx) => setStatus(ctx.isIdle() ? "idle" : "busy"));
	// agent_settled, not agent_end: pi may still retry / compact / continue
	// after agent_end. Aborted runs (Esc) settle too.
	pi.on("agent_settled", async () => setStatus("idle"));
	pi.on("session_shutdown", async () => setStatus("idle"));
}

function registerServers(pi: ExtensionAPI, configPath: string, report: (message: string) => void) {
	let servers: Record<string, Record<string, unknown>>;
	try {
		const parsed = JSON.parse(readFileSync(configPath, "utf8"));
		servers = parsed?.mcpServers ?? {};
	} catch (error) {
		report(`CoRhino: cannot read MCP config ${configPath}: ${errorMessage(error)}`);
		return;
	}
	for (const [name, server] of Object.entries(servers)) {
		const isRhino = name === "rhino";
		const config = isRhino
			? {
					description: "The Rhino instance this CoRhino panel is docked in (RhinoMCP)",
					exposure: "direct",
					...server,
				}
			: server;
		try {
			pi.registerMcpServer(isRhino ? RHINO_SERVER : name, config as never);
		} catch (error) {
			report(`CoRhino: MCP server "${name}" not registered: ${errorMessage(error)}`);
		}
	}
}

function errorMessage(error: unknown): string {
	return error instanceof Error ? error.message : String(error);
}
