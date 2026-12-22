// AppDoor for .NET Framework 4.x apps (C# 5, no packages): add this file and ship appdoor.dll beside the program.
//
//   static int Main(string[] args) {
//       if (args.Length > 0 && args[0] == "--mcp") return Door.Helper("myapp", "My App");   // what an AI app starts
//       ...
//       door = Door.Open(abilitiesJson, settingsFile, DoIt, AskThePerson);                  // in the running app
//
// DoIt and AskThePerson are called on AppDoor's own threads: use Control.Invoke to touch the window.
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AppDoorSdk
{
    /// <summary>The app's answer, asked only where the core has no card of its own (away from Windows). On Windows the core asks with its own card,
    /// and asks Windows Hello itself: no answer from the app stands in for Hello.</summary>
    public enum Said { No = 0, Yes = 1, [Obsolete("Counts as Yes: the core asks Windows Hello itself.")] YesWithHello = 2, CantAsk = 3 }

    public sealed class Door : IDisposable
    {
        /// <summary>Does one call and returns its answer as JSON or plain text. Throw to say it failed: the message is given to the agent.</summary>
        public delegate string Work(string tool, string argsJson);
        /// <summary>Does one call, knowing more about it: whether it may still change something, whether it is a dry run, and what the user lets agents reach.</summary>
        public delegate string WorkOn(Call call);
        /// <summary>One call. Good only inside the callback, on its own thread.</summary>
        public sealed class Call
        {
            internal IntPtr R;
            public string Tool, ArgsJson;
            /// <summary>Say what would change, change nothing. Tool ends in "#preview".</summary>
            public bool Preview { get { return Tool.EndsWith("#preview", StringComparison.Ordinal); } }
            /// <summary>Look whether the work was really done. Tool ends in "#verify", ArgsJson is { args, result }; answer { "verified": true, "evidence": ..., "reason": ... }.</summary>
            public bool Checking { get { return Tool.EndsWith("#verify", StringComparison.Ordinal); } }
            /// <summary>Ask right before the write: false once the user stopped agents, the agent gave up or time ran out, and always in a dry run or a check.</summary>
            public bool MayCommit { get { return R != IntPtr.Zero && appdoor_may_commit(R) == 1; } }
            /// <summary>{ "folder": [ ... ] }: what the user lets agents reach, for the scopes this tool uses.</summary>
            public string ScopesJson { get { return R == IntPtr.Zero ? "{}" : Take(appdoor_scopes(R)); } }
        }
        /// <summary>Asks the person: { tool, what, args, client, remote, strong }. With strong, Windows Hello follows a yes, asked by the core.</summary>
        public delegate Said Ask(string askJson);

        const string Dll = "appdoor";
        [StructLayout(LayoutKind.Sequential)] struct Text { public IntPtr Ptr; public UIntPtr Len; public UIntPtr Cap; }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DoFn(IntPtr tool, IntPtr args, IntPtr reply, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int AskFn(IntPtr ask, IntPtr user);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern uint appdoor_version();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int appdoor_open(byte[] manifest, byte[] settings, DoFn work, AskFn ask, IntPtr user, out IntPtr door, out Text why);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void appdoor_reply(IntPtr reply, byte[] text);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int appdoor_may_commit(IntPtr reply);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern Text appdoor_scopes(IntPtr reply);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int appdoor_emit(IntPtr door, byte[] name, byte[] data, out Text why);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern Text appdoor_get(IntPtr door, byte[] what);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int appdoor_set(IntPtr door, byte[] change, out Text why);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void appdoor_close(IntPtr door);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int appdoor_helper(byte[] id, byte[] name);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void appdoor_free(Text text);

        static byte[] Z(string s) { if (s == null) return null; return Encoding.UTF8.GetBytes(s.Replace("\0", "") + "\0"); }
        static string Read(IntPtr p) { if (p == IntPtr.Zero) return ""; int n = 0; while (Marshal.ReadByte(p, n) != 0) n++; var b = new byte[n]; Marshal.Copy(p, b, 0, n); return Encoding.UTF8.GetString(b); }
        static string Take(Text t) { if (t.Ptr == IntPtr.Zero) return ""; try { var b = new byte[checked((int)t.Len.ToUInt64())]; Marshal.Copy(t.Ptr, b, 0, b.Length); return Encoding.UTF8.GetString(b); } finally { appdoor_free(t); } }

        IntPtr door; readonly object gate = new object();
        /* kept for the life of the program: a call that ran out of time may still come back through them */
        static readonly System.Collections.Generic.List<Delegate> Kept = new System.Collections.Generic.List<Delegate>();

        Door(IntPtr d) { door = d; }
        /// <summary>Opens the app's door. Closed to every agent until the user turns it on (Set). Throws when the abilities are not valid or another copy has it.
        /// The abilities' optional "brand" ({ name, accent "#RRGGBB", icon "exe" or a .ico under the program's folder, theme auto|light|dark }) gives AppDoor's own yes card the app's name, colour and icon.</summary>
        public static Door Open(string abilitiesJson, string settingsFile, Work work, Ask ask)
        {
            if (work == null) throw new ArgumentNullException("work");
            return OpenOn(abilitiesJson, settingsFile, delegate(Call c) { return work(c.Tool, c.ArgsJson); }, ask);
        }
        /// <summary>The same, with a callback that is given the whole call. Use this one for anything that creates or changes.</summary>
        public static Door OpenOn(string abilitiesJson, string settingsFile, WorkOn work, Ask ask)
        {
            if (work == null || ask == null) throw new ArgumentNullException();
            if (appdoor_version() != 3) throw new InvalidOperationException("appdoor.dll is another version than AppDoor.cs.");
            DoFn w = delegate(IntPtr tool, IntPtr args, IntPtr reply, IntPtr user)
            {
                var c = new Call { R = reply, Tool = Read(tool), ArgsJson = Read(args) };
                try { appdoor_reply(reply, Z(work(c) ?? "")); return 0; }
                catch (Exception e) { try { appdoor_reply(reply, Z(e.Message)); } catch (Exception) { } return 1; }
                finally { c.R = IntPtr.Zero; }
            };
            AskFn a = delegate(IntPtr q, IntPtr user) { try { return (int)ask(Read(q)); } catch (Exception) { return (int)Said.No; } };
            lock (Kept) { Kept.Add(w); Kept.Add(a); }
            IntPtr d; Text why; int r = appdoor_open(Z(abilitiesJson), Z(settingsFile), w, a, IntPtr.Zero, out d, out why); string t = Take(why);
            if (r != 0) throw new InvalidOperationException(t == "" ? "The door could not be opened." : t);
            return new Door(d);
        }
        /// <summary>What is on and off, for the app's settings screen (JSON).</summary>
        public string Settings { get { return Get("settings"); } }
        /// <summary>What agents did, newest last (JSON).</summary>
        public string History { get { return Get("history"); } }
        /// <summary>What waits for a yes, runs, or was lately done (JSON). Each says whether the person is asked for it now (asking), how long they were asked in all (waiting_for_yes_ms) and how long it ran (ran_ms, null when it never began).</summary>
        public string Jobs { get { return Get("jobs"); } }
        /// <summary>The receipts of what was done, newest last, and whether none was changed or is missing (JSON).</summary>
        public string Receipts { get { return Get("receipts"); } }
        /// <summary>The emergency stop: ends what agents are doing and keeps everything out, over restarts too, until Resume. onlyChanges lets reading go on.</summary>
        public void Stop(bool onlyChanges = false) { Set(onlyChanges ? "{\"stop\":\"changes\"}" : "{\"stop\":\"all\"}"); }
        public void Resume() { Set("{\"stop\":\"none\"}"); }
        /// <summary>One of the manifest's events happened. True when the user lets agents hear of it.</summary>
        public bool Emit(string name, string dataJson) { lock (gate) { if (door == IntPtr.Zero) return false; Text why; int r = appdoor_emit(door, Z(name), Z(dataJson), out why); string t = Take(why); if (r == 1) throw new ArgumentException(t); return r == 0; } }
        string Get(string what) { lock (gate) { if (door == IntPtr.Zero) return ""; return Take(appdoor_get(door, Z(what))); } }
        /// <summary>Changes settings from the app's own screen: JSON with only the keys to change. Throws with why when it can't.</summary>
        public void Set(string changeJson) { lock (gate) { if (door == IntPtr.Zero) throw new ObjectDisposedException("Door"); Text why; int r = appdoor_set(door, Z(changeJson), out why); string t = Take(why); if (r != 0) throw new ArgumentException(t); } }
        public void Dispose() { lock (gate) { if (door != IntPtr.Zero) { appdoor_close(door); door = IntPtr.Zero; } } GC.SuppressFinalize(this); }
        /// <summary>The program an AI app starts (YourApp.exe --mcp): passes its messages to the running app. Return this from Main.</summary>
        public static int Helper(string appId, string appName) { return appdoor_helper(Z(appId), Z(appName)); }
    }
}
