using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

internal sealed class ActivitySnapshot
{
    internal readonly int Count;
    internal readonly bool Attention;
    internal ActivitySnapshot(int count, bool attention) { Count = count; Attention = attention; }
}

internal sealed class SessionActivity : IDisposable
{
    private sealed class Journal
    {
        internal long ObservedLength = -1, CompleteOffset;
        internal bool Started, WriterAlive, Seen;
        internal DateTime TurnTime, OwnerChecked;
        internal DateTime Failure;
        internal Dictionary<string, bool> Requests = new Dictionary<string, bool>();
    }

    private const int Block = 32768, Overlap = 384;
    private static readonly Encoding Bytes = Encoding.GetEncoding(28591);
    private static readonly Regex Marker = new Regex(
        @"\n\{\s*""timestamp""\s*:\s*""(?<time>[^""]{1,48})""\s*,\s*(?:""ordinal""\s*:\s*\d+\s*,\s*)?""type""\s*:\s*""event_msg""\s*,\s*""payload""\s*:\s*\{\s*""type""\s*:\s*""(?<event>task_started|task_complete|turn_aborted|turn_failed)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly string root;
    private readonly Dictionary<string, Journal> files = new Dictionary<string, Journal>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new object();
    private readonly ManualResetEvent quit = new ManualResetEvent(false);
    private readonly Thread worker;
    private FileSystemWatcher watcher;
    private bool rescan = true;
    private int sweep;
    private ActivitySnapshot snapshot = new ActivitySnapshot(0, false);
    private readonly string receipt;
    private long acknowledged;
    internal ActivitySnapshot Current { get { return Volatile.Read(ref snapshot); } }

    internal SessionActivity(string directory)
    {
        root = directory;
        string home = Path.GetDirectoryName(root);
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTrayOrb");
        // A separate receipt per Codex home also isolates portable installations.
        using (var sha = System.Security.Cryptography.SHA256.Create())
            receipt = Path.Combine(data, BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(home.ToUpperInvariant()))).Replace("-", "") + ".read");
        long value;
        acknowledged = DateTime.UtcNow.Ticks;
        try
        {
            if (File.Exists(receipt) && long.TryParse(File.ReadAllText(receipt), out value)) acknowledged = value;
            else AcknowledgeFailures();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        worker = new Thread(Run) { Name = "Codex activity", IsBackground = true };
        worker.Start();
    }

    internal void AcknowledgeFailures()
    {
        long value = DateTime.UtcNow.Ticks;
        Interlocked.Exchange(ref acknowledged, value);
        try { Directory.CreateDirectory(Path.GetDirectoryName(receipt)); File.WriteAllText(receipt, value.ToString(CultureInfo.InvariantCulture)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Hint(object sender, FileSystemEventArgs e)
    {
        lock (gate) dirty.Add(e.FullPath);
    }

    private void Discover()
    {
        if (!Directory.Exists(root)) return;
        if (watcher == null)
        {
            watcher = new FileSystemWatcher(root, "*.jsonl") {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += Hint;
            watcher.Created += Hint;
            watcher.Renamed += Hint;
            watcher.Deleted += Hint;
            watcher.Error += delegate { lock (gate) rescan = true; };
            watcher.EnableRaisingEvents = true;
        }
        foreach (string p in Directory.EnumerateFiles(root, "rollout-*.jsonl", SearchOption.AllDirectories))
            if (!files.ContainsKey(p)) files[p] = new Journal();
    }

    private static long LastCompleteOffset(FileStream stream, long end, long floor, byte[] buffer)
    {
        while (end > floor)
        {
            int size = (int)Math.Min(Block, end-floor);
            long start = end-size;
            stream.Position = start;
            int n = ReadBlock(stream, buffer, size);
            if (n == 0) return floor;
            int nl = Array.LastIndexOf(buffer, (byte)10, n-1, n);
            if (nl >= 0) return start+nl+1;
            end = start;
        }
        return floor;
    }

    private static int ReadBlock(Stream stream, byte[] block, int size)
    {
        int n = 0, add;
        while (n < size && (add = stream.Read(block, n, size-n)) != 0) n += add;
        return n;
    }

    // Search backwards so an already-completed long chat usually costs one
    // block. Overlap permits a header to straddle two reads.
    private static void ReadLatest(FileStream stream, Journal state, long size, long readThrough)
    {
        bool reset = state.ObservedLength < 0 || size < state.CompleteOffset;
        if (reset)
        {
            state.CompleteOffset = 0; state.Started = false;
            state.Requests.Clear(); state.Failure = DateTime.MinValue;
        }
        var buffer = new byte[Block];
        long end = LastCompleteOffset(stream, size, state.CompleteOffset, buffer);
        long scanFrom = state.CompleteOffset;
        if (reset)
        {
            // Reconstruct the newest turn at startup. Subsequent writes are
            // consumed in order, including a question and completion in one flush.
            long cursor = end;
            string suffix = "";
            bool first = true, found = false;
            while (cursor > 0 && !found)
            {
                int length = (int)Math.Min(Block, cursor);
                long start = cursor - length;
                stream.Position = start;
                string text = Bytes.GetString(buffer, 0, ReadBlock(stream, buffer, length));
                var hits = Marker.Matches((start == 0 ? "\n" : "") + text + suffix);
                for (int j = hits.Count - 1; j >= 0; --j)
                {
                    var hit = hits[j];
                    DateTime time;
                    bool isStart = hit.Groups["event"].Value == "task_started";
                    if (first && !isStart && DateTime.TryParse(hit.Groups["time"].Value,
                        CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out time) &&
                        time.Ticks <= readThrough && time < DateTime.UtcNow.AddDays(-1))
                    { scanFrom = end; found = true; break; }
                    first = false;
                    if (isStart) { scanFrom = start + hit.Index + (start == 0 ? 0 : 1); found = true; break; }
                }
                suffix = text.Substring(0, Math.Min(Overlap, text.Length));
                cursor = start;
            }
        }
        if (scanFrom < end) ReadSignals(stream, scanFrom, end, buffer, state);
        state.CompleteOffset = end;
        state.ObservedLength = size;
    }

    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 1024*1024, RecursionLimit = 128 };
    private static object Field(Dictionary<string,object> d, string key)
    {
        object value;
        return d != null && d.TryGetValue(key, out value) ? value : null;
    }
    private static void ReadSignals(FileStream s, long pos, long end, byte[] block, Journal state)
    {
        s.Position = pos;
        // Read precisely the newline-terminated snapshot. Discard very large
        // output records; they cannot introduce a user interaction.
        using (var line = new MemoryStream())
        {
            bool over = false;
            while (pos < end)
            {
                int n = ReadBlock(s, block, (int)Math.Min(block.Length, end-pos));
                if (n == 0) break;
                for (int i = 0; i < n; )
                {
                    int nl = Array.IndexOf(block, (byte)10, i, n-i);
                    int stop = nl < 0 ? n : nl;
                    if (!over && line.Length+stop-i <= 1024*1024) line.Write(block,i,stop-i);
                    else over = true;
                    if (nl < 0) break;
                    if (!over) InspectLine(line, state);
                    line.SetLength(0); over = false; i = nl+1;
                }
                pos += n;
            }
        }
    }
    private static void InspectLine(MemoryStream line, Journal state)
    {
        byte[] data = line.GetBuffer();
        string head = Bytes.GetString(data,0,(int)Math.Min(600,line.Length));
        bool possible = head.Contains("\"task_complete\"") || head.Contains("\"turn_failed\"") ||
            head.Contains("\"task_started\"") || head.Contains("\"turn_aborted\"") ||
            head.Contains("\"function_call\"") || head.Contains("\"AgentMessage\"") ||
            (state.Requests.Count != 0 && (head.Contains("\"function_call_output\"") ||
             head.Contains("\"user_message\"") || head.Contains("\"role\":\"user\"")));
        if (!possible) return;
        try
        {
            var env = Json.Deserialize<Dictionary<string,object>>(Encoding.UTF8.GetString(data,0,(int)line.Length));
            var p = Field(env,"payload") as Dictionary<string,object>;
            string type = Field(p,"type") as string, envelope = Field(env,"type") as string;
            string id = Field(p,"call_id") as string;
            if (envelope == "event_msg" && (type == "task_started" || type == "task_complete" || type == "turn_failed" || type == "turn_aborted"))
            {
                DateTime time;
                if (DateTime.TryParse(Field(env,"timestamp") as string, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time)) state.TurnTime = time;
                state.Started = type == "task_started";
                state.OwnerChecked = DateTime.MinValue;
                bool failed = type == "turn_failed" || Field(p,"error") != null;
                state.Failure = failed ? state.TurnTime : DateTime.MinValue;
                if (type == "task_complete" && !failed)
                {
                    // An async question may outlive the turn that displayed it.
                    foreach (string key in state.Requests.Where(r => !r.Value).Select(r => r.Key).ToArray()) state.Requests.Remove(key);
                }
                else state.Requests.Clear();
                return;
            }
            if (envelope == "event_msg" && type == "item_completed")
            {
                var item = Field(p,"item") as Dictionary<string,object>;
                var questions = Field(item,"questions") as System.Collections.ICollection;
                var itemId = Field(item,"id") as string;
                if (Field(item,"type") as string == "AgentMessage" && Field(item,"delivery") as string == "async" &&
                    questions != null && questions.Count != 0 && itemId != null) state.Requests[itemId] = true;
            }
            if (envelope == "response_item" && type == "function_call" && id != null)
            {
                string name = Field(p,"name") as string;
                if (name == "request_user_input_async" || name == "request_user_input" || name == "request_permissions")
                    state.Requests[id] = name == "request_user_input_async";
            }
            bool asyncQuestion;
            if (envelope == "response_item" && type == "function_call_output" && id != null &&
                state.Requests.TryGetValue(id,out asyncQuestion))
            {
                string output = Field(p,"output") as string;
                if (!asyncQuestion || output == null || !Regex.IsMatch(output, @"""accepted""\s*:\s*true"))
                    state.Requests.Remove(id);
            }
            bool reply = envelope == "event_msg" && type == "user_message";
            if (envelope == "response_item" && type == "message" && Field(p,"role") as string == "user")
            {
                var parts = Field(p,"content") as System.Collections.IEnumerable;
                if (parts != null) foreach (var part in parts)
                {
                    string text = Field(part as Dictionary<string,object>,"text") as string;
                    if (!String.IsNullOrWhiteSpace(text) && !text.TrimStart().StartsWith("<environment_context>",StringComparison.Ordinal)) reply = true;
                }
            }
            if (reply) foreach (var key in state.Requests.Where(pair => pair.Value).Select(pair => pair.Key).ToArray()) state.Requests.Remove(key);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private void Update(string path, Journal state, DateTime now)
    {
        using (var s = new FileStream(path, FileMode.Open, FileAccess.Read,
                                      FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess))
        {
            long size = s.Length;
            if (size != state.ObservedLength) ReadLatest(s, state, size, Interlocked.Read(ref acknowledged));
        }
        if (state.Started && now-state.OwnerChecked >= TimeSpan.FromSeconds(state.WriterAlive ? 5 : 90))
        {
            bool? alive = JournalOwner.HasCodexWriter(path, state.TurnTime);
            if (alive.HasValue) state.WriterAlive = alive.Value;
            state.OwnerChecked = now;
        }
        state.Seen = true;
    }

    private void Run()
    {
        DateTime nextScan = DateTime.MinValue;
        DateTime nextPromptCheck = DateTime.MinValue;
        bool visiblePrompt = false;
        do
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                HashSet<string> changed;
                bool scan;
                lock (gate)
                {
                    changed = new HashSet<string>(dirty, StringComparer.OrdinalIgnoreCase);
                    dirty.Clear();
                    scan = rescan;
                    rescan = false;
                }
                if (scan || now >= nextScan) { Discover(); nextScan = now.AddSeconds(watcher == null ? 2 : 30); }
                foreach (string p in changed)
                    if (!files.ContainsKey(p) && Path.GetFileName(p).StartsWith("rollout-", StringComparison.OrdinalIgnoreCase))
                        files[p] = new Journal();
                var keys = files.Keys.ToArray();
                // Also poll existing open files. Windows can defer directory
                // change notifications while a journal writer has it open.
                int limit = Math.Min(96, keys.Length);
                for (int i = 0; i < keys.Length; i++)
                {
                    if (quit.WaitOne(0)) return;
                    string p = keys[i];
                    var state = files[p];
                    if (state.Seen && !state.Started && !changed.Contains(p) &&
                        (i-sweep+keys.Length)%keys.Length >= limit) continue;
                    try { Update(p, state, now); }
                    catch (FileNotFoundException) { files.Remove(p); }
                    catch (DirectoryNotFoundException) { files.Remove(p); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                sweep = keys.Length == 0 ? 0 : (sweep+limit)%keys.Length;
                int running = files.Values.Count(v => v.Started && v.WriterAlive);
                if (running == 0) visiblePrompt = false;
                else if (now >= nextPromptCheck)
                {
                    visiblePrompt = DesktopPrompts.NeedsUser();
                    nextPromptCheck = now.AddSeconds(2);
                }
                long readThrough = Interlocked.Read(ref acknowledged);
                bool needsUser = visiblePrompt || files.Values.Any(v =>
                    (v.Requests.Count != 0 && (!v.Started || v.WriterAlive)) || v.Failure.Ticks > readThrough);
                Volatile.Write(ref snapshot, new ActivitySnapshot(running, needsUser));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        } while (!quit.WaitOne(650));
    }

    public void Dispose()
    {
        quit.Set();
        worker.Join();
        if (watcher != null) watcher.Dispose();
        quit.Dispose();
    }
}

// A killed app can leave a task_started journal without a terminal event.
// Restart Manager is used read-only to confirm its Codex writer still exists.
internal static class JournalOwner
{
    [StructLayout(LayoutKind.Sequential)] private struct UniqueProcess { public uint Pid; public System.Runtime.InteropServices.ComTypes.FILETIME Start; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Info
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string Service;
        public uint Type, Status, Session;
        public int Restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode)] private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode)] private static extern int RmRegisterResources(uint session, uint n, string[] files, uint appCount, IntPtr apps, uint svcCount, IntPtr services);
    [DllImport("rstrtmgr.dll")] private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] Info[] apps, ref uint reason);
    [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint session);

    internal static bool? HasCodexWriter(string path, DateTime turnTime)
    {
        uint h;
        if (RmStartSession(out h, 0, new StringBuilder(33)) != 0) return null;
        try
        {
            if (RmRegisterResources(h, 1, new[] { path }, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return null;
            var items = new Info[8];
            uint n = (uint)items.Length, needed, reason = 0;
            int result = RmGetList(h, out needed, ref n, items, ref reason);
            if (result == 234)
            {
                items = new Info[needed]; n = needed;
                result = RmGetList(h, out needed, ref n, items, ref reason);
            }
            if (result != 0) return null;
            for (int i = 0; i < n; i++)
            {
                string name = items[i].Name ?? "";
                if (String.IsNullOrWhiteSpace(name))
                {
                    try
                    {
                        using (var process = System.Diagnostics.Process.GetProcessById((int)items[i].Process.Pid))
                            name = process.ProcessName;
                    }
                    catch (ArgumentException) { continue; }
                    catch (System.ComponentModel.Win32Exception) { continue; }
                    catch (InvalidOperationException) { continue; }
                }
                if (!name.StartsWith("codex", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("chatgpt", StringComparison.OrdinalIgnoreCase)) continue;
                var time = items[i].Process.Start;
                long stamp = ((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;
                if (DateTime.FromFileTimeUtc(stamp) <= turnTime.AddSeconds(2)) return true;
            }
            return false;
        }
        finally { RmEndSession(h); }
    }
}
