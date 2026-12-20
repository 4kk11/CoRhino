using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using CoRhino.Cli;

namespace CoRhino.Panel
{
    /// <summary>
    /// Scans pi's session store for the sessions recorded under CoRhino's shared
    /// workspace — one dir (Workspace.PiSessionsDir, which every pi tab is
    /// launched with via --session-dir). The pi counterpart of SessionsCatalog,
    /// same regime: knows nothing about the WebView or tabs, keeps an allowlist
    /// of what the last scan saw (resume/delete only accept ids from that set),
    /// and runs on a background thread.
    ///
    /// Format (pi docs/session-format.md, verified on pi 1.10.0): files are
    /// &lt;timestamp&gt;_&lt;sessionId&gt;.jsonl; the first line is the header
    /// {"type":"session","id","timestamp","cwd"}; user turns are
    /// {"type":"message","message":{"role":"user","content":...}}; a /name
    /// rename appends {"type":"session_info","name":...} (latest wins). Pi
    /// does not auto-title, so the title is that name, else the first prompt.
    /// Deletion is a plain file delete (documented as supported).
    /// </summary>
    static class PiSessionsCatalog
    {
        sealed record KnownSession(string JsonlPath, string Title);

        // sessionId → facts from the most recent Scan. Replaced wholesale (never
        // mutated) → volatile read is enough. Same pattern as SessionsCatalog.
        static volatile Dictionary<string, KnownSession>? _known;

        public static IReadOnlyList<SessionInfo> Scan()
        {
            var sessions = new List<SessionInfo>();
            var known = new Dictionary<string, KnownSession>(StringComparer.Ordinal);
            try
            {
                ScanDir(SessionNames.LoadAll(), sessions, known);
            }
            catch (Exception ex)
            {
                Log.Write($"[CoRhino] Pi sessions scan failed: {ex.GetType().Name}: {ex.Message}");
            }
            _known = known;
            return sessions.OrderByDescending(s => s.LastActivityUtc).ToList();
        }

        /// <summary>Resume/delete gate: only sessions the last scan listed are actionable.</summary>
        public static bool TryGetKnown(string sessionId, out string jsonlPath)
        {
            jsonlPath = string.Empty;
            if (_known == null || !_known.TryGetValue(sessionId, out var k)) return false;
            jsonlPath = k.JsonlPath;
            return true;
        }

        /// <summary>Auto title from the last scan, for tab labels. False for unscanned/fresh ids.</summary>
        public static bool TryGetKnownTitle(string sessionId, out string title)
        {
            title = string.Empty;
            if (_known == null || !_known.TryGetValue(sessionId, out var k)) return false;
            title = k.Title;
            return true;
        }

        /// <summary>
        /// The transcript of a pi session, for the orchestration manifest. Not
        /// derivable from the id alone (the file name carries the creation
        /// timestamp), so it is looked up; null until pi has created the file.
        /// </summary>
        internal static string? FindTranscriptPath(string sessionId)
        {
            try
            {
                var dir = Workspace.PiSessionsDir;
                if (!Directory.Exists(dir)) return null;
                return Directory.GetFiles(dir, "*_" + sessionId + ".jsonl", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault();
            }
            catch (Exception)
            {
                return null;
            }
        }

        static void ScanDir(Dictionary<string, string> names,
            List<SessionInfo> into, Dictionary<string, KnownSession> known)
        {
            var dir = Workspace.PiSessionsDir;
            string[] files;
            try
            {
                if (!Directory.Exists(dir)) return;
                files = Directory.GetFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                Log.Write($"[CoRhino] Pi sessions scan failed ({dir}): {ex.GetType().Name}: {ex.Message}");
                return;
            }

            foreach (var file in files)
            {
                try
                {
                    var meta = ExtractMeta(file);
                    if (meta.SessionId == null) continue;
                    // A tab that was opened and closed without talking leaves a
                    // header-only file — not worth a row.
                    if (!meta.HasContent) continue;
                    var id = meta.SessionId;
                    var title = CleanTitle(meta.Name ?? meta.FirstPrompt) ?? id.Substring(0, Math.Min(8, id.Length));
                    into.Add(new SessionInfo
                    {
                        SessionId = id,
                        Title = title,
                        CustomName = names.TryGetValue(id, out var n) ? n : null,
                        StartedAtUtc = meta.StartedAtUtc ?? File.GetCreationTimeUtc(file),
                        LastActivityUtc = File.GetLastWriteTimeUtc(file),
                        Cli = AgentCliKind.Pi,
                    });
                    known[id] = new KnownSession(file, title);
                }
                catch (Exception ex)
                {
                    Log.Write($"[CoRhino] Pi session read failed ({file}): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        sealed record Meta(string? SessionId, DateTime? StartedAtUtc, string? FirstPrompt, string? Name, bool HasContent);

        const int HeadChunk = 256 * 1024;
        const int TailChunk = 256 * 1024;

        // The head yields the header (id/started) and the first user prompt;
        // the tail, scanned backwards, yields the latest session_info name.
        // A file bigger than the head chunk has turns by definition (the
        // header plus the first system message is far smaller), so it counts
        // as having content even when the first user line sits past the chunk.
        static Meta ExtractMeta(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = fs.Length; // snapshot once (concurrent append)
            var buf = new byte[Math.Min(length, HeadChunk)];
            var read = ReadFully(fs, buf);
            var text = Encoding.UTF8.GetString(buf, 0, read);
            var lines = text.Split('\n');
            var truncated = read < length;
            var usable = truncated ? lines.Length - 1 : lines.Length;

            string? id = null, firstPrompt = null;
            DateTime? startedAt = null;
            var hasUser = false;
            for (var i = 0; i < usable; i++)
            {
                var line = lines[i];
                if (i == 0)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("type", out var t) && t.GetString() == "session")
                        {
                            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                                id = idEl.GetString();
                            if (root.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.String &&
                                DateTimeOffset.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts))
                                startedAt = ts.UtcDateTime;
                        }
                    }
                    catch (JsonException) { }
                    if (id == null) return new Meta(null, null, null, null, false); // not a pi session file
                    continue;
                }

                if (!line.Contains("\"role\":\"user\"")) continue; // cheap pre-filter
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var t) || t.GetString() != "message") continue;
                    if (!root.TryGetProperty("message", out var msg)) continue;
                    if (!msg.TryGetProperty("role", out var role) || role.GetString() != "user") continue;
                    hasUser = true;
                    var prompt = ExtractText(msg);
                    if (!string.IsNullOrWhiteSpace(prompt)) { firstPrompt = prompt; break; }
                }
                catch (JsonException) { /* torn or odd line — skip */ }
            }

            var name = ParseTailName(fs, length);
            return new Meta(id, startedAt, firstPrompt, name, hasUser || truncated);
        }

        static string? ParseTailName(FileStream fs, long length)
        {
            var start = Math.Max(0, length - TailChunk);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[length - start];
            var read = ReadFully(fs, buf);
            var text = Encoding.UTF8.GetString(buf, 0, read);
            if (start > 0)
            {
                // Discard up to the first newline so a mid-line seek can't
                // corrupt the first parsed line.
                var nl = text.IndexOf('\n');
                text = nl >= 0 ? text.Substring(nl + 1) : string.Empty;
            }
            var lines = text.Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (!line.Contains("\"type\":\"session_info\"")) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var t) || t.GetString() != "session_info") continue;
                    // The latest entry wins — a cleared name (no/empty field)
                    // means "no name" even if an older entry had one.
                    if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(n.GetString()))
                        return n.GetString();
                    return null;
                }
                catch (JsonException) { }
            }
            return null;
        }

        // content is a string or an array of blocks ({type:"text",text}).
        static string? ExtractText(JsonElement msg)
        {
            if (!msg.TryGetProperty("content", out var content)) return null;
            if (content.ValueKind == JsonValueKind.String) return content.GetString();
            if (content.ValueKind != JsonValueKind.Array) return null;
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    block.TryGetProperty("type", out var bt) && bt.GetString() == "text" &&
                    block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    return txt.GetString();
            }
            return null;
        }

        // Single display line, capped — prompts can be multi-KB pastes.
        static string? CleanTitle(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var t = raw!.Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (t.Contains("  ")) t = t.Replace("  ", " ");
            return t.Length > 120 ? t.Substring(0, 120) + "…" : t;
        }

        static int ReadFully(Stream s, byte[] buf)
        {
            var total = 0;
            while (total < buf.Length)
            {
                var n = s.Read(buf, total, buf.Length - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }
    }
}
