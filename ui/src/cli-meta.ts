// The agent CLIs a tab can run — the wire enum shared with the host
// (createTab / onTabCreated / onCliAvailability / onSessionsList). One table
// for every place that shows a CLI (tab badge, + menu, sessions drawer,
// setup view), so adding a CLI is a row here plus a color in main.ts.
export type CliKind = 'claude' | 'codex' | 'pi'

export const CLI_ORDER: CliKind[] = ['claude', 'codex', 'pi']

export const CLI_META: Record<CliKind, { name: string; badge: string }> = {
  claude: { name: 'Claude Code', badge: '●' },
  codex: { name: 'Codex', badge: '◆' },
  pi: { name: 'Pi', badge: 'π' },
}

// Inbound values from the host; anything unknown falls back to claude (the
// host's own default for an absent cli field).
export function toCliKind(value: unknown): CliKind {
  return value === 'codex' || value === 'pi' ? value : 'claude'
}
