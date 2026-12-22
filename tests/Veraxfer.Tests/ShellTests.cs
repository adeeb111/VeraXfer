using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Veraxfer.Engine.Agents;
using Veraxfer.Engine.Delivery;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Store;
using Veraxfer.Engine.Terminal;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// The Terminal (Veraxfer.Engine.Terminal.Shell): AdeeboMeter's shell checks ported (SelfTest.Shell.cs), the language, the
/// fence around /downloads and /data, what a line needs, and VeraXfer's own commands against a real AgentDesk.
/// </summary>
[Collection(AppDataCollection.Name)]
public sealed class ShellTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vx-shell-" + Guid.NewGuid().ToString("N"));
    private readonly string _downloads, _scratch, _outside;
    private readonly JobManager _manager;
    private readonly MemTarget _server = new();

    public ShellTests()
    {
        _downloads = Path.Combine(_dir, "Downloads");
        _scratch = Path.Combine(_dir, "data", "terminal");
        _outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(_downloads);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "TOPSECRET\n");
        Environment.SetEnvironmentVariable("VERAXFER_DATA", Path.Combine(_dir, "data"));
        var settings = new Settings { DefaultFolder = _downloads, AutoFindHashes = false };
        settings.Destinations.Add(new DestinationProfile { Name = "box", Host = "box.example", RemoteFolder = "/up" });
        _manager = new JobManager(settings) { TargetFactory = _ => _server, ApplyCategoryRecipes = false };
    }

    public void Dispose()
    {
        _manager.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Collects what the shell writes; answers its questions with <see cref="Answer"/>.</summary>
    private sealed class Screen : IShellScreen
    {
        private readonly StringBuilder _all = new();
        public readonly List<(string Text, ShellColor Color)> Parts = new();
        public string? Answer;
        public int Asked, Cleared;
        public bool AskCancelled;
        public void Write(string text, ShellColor color) { lock (_all) { _all.Append(text); Parts.Add((text, color)); } }
        /* -1: answers at once; otherwise waits this long for Answer (or until ct, as the window does) */
        public int AnswerAfterMs = -1;
        public string? Ask(string question, bool secret, CancellationToken ct)
        {
            Asked++;
            Write(question, ShellColor.Amber);
            if (AnswerAfterMs < 0) return Answer;
            if (!ct.WaitHandle.WaitOne(AnswerAfterMs)) return Answer;
            AskCancelled = true;
            return null;
        }
        public void Clear() => Cleared++;
        public string Text { get { lock (_all) return _all.ToString().Replace("\r", "", StringComparison.Ordinal); } }
        public void Reset() { lock (_all) { _all.Clear(); Parts.Clear(); } }
    }

    private AgentDesk Desk(AgentLevel level = AgentLevel.Act)
        => new(_manager, step => Task.FromResult(step()), (_, _) => Task.FromResult(true), new AgentAccess { Level = level, AskFirst = false });

    private Shell NewShell(AgentDesk? desk = null, bool headless = false, bool mayAct = true, TimeSpan? limit = null)
    {
        var d = desk ?? Desk();
        return new Shell(new ShellHost
        {
            DownloadFolder = () => _downloads, ScratchFolder = _scratch, Call = d.CallAsync, Headless = headless, MayAct = mayAct, TimeLimit = limit ?? TimeSpan.FromMinutes(5),
        });
    }

    private static (int Exit, string Out) Run(Shell sh, string line, CancellationToken ct = default)
    {
        var s = new Screen();
        int ex = sh.Run(line, s, ct);
        return (ex, s.Text);
    }

    private static string Lines(string s) => string.Join(",", s.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries));

    // ================================================================ AdeeboMeter's SelfTest.Shell.cs, ported

    [Fact]
    public void A_pasted_Windows_path_keeps_its_backslashes()
    {
        var w = Shell.LexWords("cd C:\\Users\\me\\Documents\\x.txt");
        Assert.Equal(new[] { "cd", "C:/Users/me/Documents/x.txt" }, w);
        Assert.Equal(new[] { "ls", "d:/" }, Shell.LexWords("ls d:\\"));
        var e = Shell.LexWords("echo a\\ b \\$x");
        Assert.Equal(3, e.Count);
        Assert.Equal("a b", e[1]);
    }

    [Fact]
    public void Sort_V_and_h_order()
    {
        var sh = NewShell();
        Assert.Equal("v1.2,v1.10", Lines(sh.TestShell("printf 'v1.10\\nv1.2\\n' | sort -V", out _)));
        Assert.Equal("1.9.9,1.10.0", Lines(sh.TestShell("printf '1.10.0\\n1.9.9\\n' | sort -V", out _)));
        Assert.True(Shell.HumanNum("10K") < Shell.HumanNum("2M") && Shell.HumanNum("2M") < Shell.HumanNum("1G"));
    }

    private static string Awk(string prog, string input)
    {
        var a = new ShellAwk(prog, " ", new List<KeyValuePair<string, string>>());
        var o = new StringBuilder();
        a.Out = x => o.Append(x);
        a.Cancelled = () => false;
        try { a.Run(new List<string> { input }); }
        catch (FormatException e) { return "ERR " + e.Message; }
        return o.ToString().Trim();
    }

    [Fact]
    public void Awk_caps_NF_and_field_numbers_and_prints_big_numbers_in_full()
    {
        var r = Awk("{NF=2000000000; print}", "a b");
        Assert.StartsWith("ERR", r, StringComparison.Ordinal);
        Assert.Contains("100,000", r, StringComparison.Ordinal);
        Assert.Equal("a b", Awk("{NF=2; print}", "a b c"));
        Assert.StartsWith("ERR", Awk("{x=1e20; print $x}", "a"), StringComparison.Ordinal);
        Assert.Equal("100000000000000000000", Awk("{printf \"%d\", 1e20}", "a"));
        Assert.Equal("-42", Awk("{printf \"%d\", -42.7}", "a"));
        Assert.Equal("10000000000000000", Awk("{print 10000000000000000}", "a"));
        Assert.Equal("1", Awk("{x = \"10\"; y = \"9\"; print (x < y)}", "a"));
        Assert.Equal("0", Awk("{x = $1; y = $2; print (x < y)}", "10 9"));
    }

    [Fact]
    public void A_pasted_session_keeps_only_its_commands_and_ls_dates_and_sizes_are_Linux_s()
    {
        var sess = new List<string> { "user@box:~$ ls -l", "total 8", "-rw-r--r-- 1 me me 120 Dec 17 12:30 a (copy).txt", "user@box:~$ for x in 1 2; do", "> echo $x", "> done", "1", "2", "PS C:\\Users\\me> dir" };
        var k = Shell.TranscriptCommands(sess, out var dr);
        Assert.NotNull(k);
        Assert.Equal(new[] { "ls -l", "for x in 1 2; do\necho $x\ndone", "dir" }, k);
        Assert.Equal(4, dr);
        Assert.Null(Shell.TranscriptCommands(new List<string> { "cd /data", "grep x f" }, out _));
        Assert.Null(Shell.TranscriptCommands(new List<string> { "user@box:~$ cd /data", "user@box:/data$ ls" }, out _));
        foreach (var (n, want) in new[] { (0L, "0"), (1023L, "1023"), (1024L, "1.0K"), (4097L, "4.1K"), (43000000L, "42M"), (10L * 1048576 - 1, "10M") })
            Assert.Equal(want, Shell.LsHuman(n));
        var now = new DateTime(2026, 12, 17, 12, 0, 0);
        Assert.Equal("Dec  3 09:05", Shell.LsWhen(new DateTime(2026, 12, 3, 9, 5, 0), now));
        Assert.Equal("Jan 30  2025", Shell.LsWhen(new DateTime(2025, 1, 30, 9, 5, 0), now));
    }

    [Fact]
    public void Big_files_stream_through_cat_sed_cut_uniq_nl_and_ls_l_is_Linux_s()
    {
        var sh = NewShell();
        var bd = Path.Combine(_scratch, "big");
        Directory.CreateDirectory(bd);
        var big = new StringBuilder();
        for (int i = 1; i <= 400; i++) big.Append("t" + i + " a,b,c\r\n");
        big.Append("t400 a,b,c\r\n");
        File.WriteAllText(Path.Combine(bd, "log.txt"), big.ToString());
        long cap0 = Shell.ShReadCap;
        try
        {
            /* the file is "big" now: about 4 KB */
            Shell.ShReadCap = 1000;
            string o = sh.TestShell("cd /data/big; sed -n '/^t399 /,$p' log.txt", out int ex);
            Assert.Equal(0, ex);
            Assert.Equal("t399 a,b,c\nt400 a,b,c\nt400 a,b,c", o.Trim());
            Assert.Equal("t400 a,b,c", sh.TestShell("cd /data/big; sed -n '$p' log.txt", out _).Trim());
            Assert.Equal("401", sh.TestShell("cd /data/big; cut -d, -f2 log.txt | wc -l", out _).Trim());
            Assert.Equal("t400 a,b,c", sh.TestShell("cd /data/big; uniq -d log.txt", out _).Trim());
            o = sh.TestShell("cd /data/big; nl log.txt | tail -1", out _);
            Assert.Contains("401", o, StringComparison.Ordinal);
            Assert.Contains("t400", o, StringComparison.Ordinal);
            o = sh.TestShell("cd /data/big; cat log.txt | tail -1", out ex);
            Assert.Equal(0, ex);
            Assert.Equal("t400 a,b,c", o.Trim());
            o = sh.TestShell("cd /data/big; sort log.txt", out ex);
            Assert.NotEqual(0, ex);
            Assert.Contains("needs the file whole", o, StringComparison.Ordinal);
            o = sh.TestShell("cd /data/big; sed -n 1p nothere.txt log.txt", out ex);
            Assert.NotEqual(0, ex);
            Assert.DoesNotContain("t1 ", o, StringComparison.Ordinal);
        }
        finally { Shell.ShReadCap = cap0; }
        string l = sh.TestShell("cd /data/big; ls -l", out _);
        var row = l.Split('\n').FirstOrDefault(z => z.EndsWith("log.txt", StringComparison.Ordinal));
        Assert.StartsWith("total ", l, StringComparison.Ordinal);
        Assert.NotNull(row);
        Assert.Matches(@"^-rw-r--r-- 1 \S+ \S+ +\d+ [A-Z][a-z]{2} [ \d]\d (\d\d:\d\d| \d{4}) log\.txt$", row);
        row = sh.TestShell("cd /data/big; ls -lh", out _).Split('\n').FirstOrDefault(z => z.EndsWith("log.txt", StringComparison.Ordinal));
        Assert.Matches(@" 4\.6K ", row ?? "");
    }

    [Fact]
    public void Xxd_c_and_ls_keep_to_what_they_show()
    {
        var sh = NewShell();
        string o = sh.TestShell("echo hi | xxd -c 2000000000", out int ex);
        Assert.Equal(0, ex);
        Assert.True(o.Length <= 2000, o.Length + " chars");
        Assert.Contains("6869", o, StringComparison.Ordinal);
        var d = Path.Combine(_scratch, "lsorder");
        Directory.CreateDirectory(d);
        foreach (var n in new[] { "b.txt", "A.txt", "c.txt" }) File.WriteAllText(Path.Combine(d, n), n);
        Directory.CreateDirectory(Path.Combine(d, "zdir"));
        Assert.Equal("zdir,A.txt,b.txt,c.txt", Lines(sh.TestShell("cd /data/lsorder; ls -1", out _)));
        Assert.Equal("c.txt,b.txt,A.txt,zdir", Lines(sh.TestShell("cd /data/lsorder; ls -1r", out _)));
    }

    [Fact]
    public void Deep_nesting_stops_with_a_message_on_a_1_MB_stack()
    {
        static string Rep(string s, int n) => string.Join(" ", Enumerable.Repeat(s, n));
        var cases = new List<string[]>
        {
            new[] { "[ " + Rep("!", 50000) + " -n x ]", "nested more than 200 deep" },
            new[] { "[[ " + Rep("(", 50000) + " x == x " + Rep(")", 50000) + " ]]", "nested more than 200 deep" },
            new[] { "[[ " + Rep("!", 50000) + " -n x ]]", "nested more than 200 deep" },
            new[] { "expr " + Rep("\\(", 30000) + " 1 " + Rep("\\)", 30000), "nested more than 200 deep" },
            new[] { "echo '" + new string('(', 50000) + "1" + new string(')', 50000) + "' | bc", "nested more than 200 deep" },
            new[] { "bc <<< '" + new string('-', 50000) + "1'", "nested more than 200 deep" },
            new[] { "echo 1 | jq '" + string.Concat(Enumerable.Repeat("select(", 3000)) + "." + new string(')', 3000) + "'", "nested more than 64 deep" },
            new[] { "awk 'BEGIN { print " + new string('(', 20000) + "1" + new string(')', 20000) + " }'", "nested more than 100 deep" },
            new[] { "awk 'BEGIN { print " + new string('!', 20000) + "1 }'", "nested more than 100 deep" },
            new[] { "awk 'BEGIN { print 1" + string.Concat(Enumerable.Repeat("+1", 30000)) + " }'", "30001" },
            new[] { "alias " + string.Join(" ", Enumerable.Range(1, 300).Select(i => "qa" + i + "=qa" + (i + 1))) + " qa301='echo end'; qa1; echo $?", "aliases nested 40 deep" },
            new[] { "echo $((64#zzzzzzzzzzzzzzzzzzzzzzzz))", "too big" },
            new[] { "echo $((07777777777777777777777777))", "too big" },
            new[] { "x=$(seq 1 3 | head -n -2147483648); echo \"[$x]\"; seq 1 3 | tail -n -2147483648 | tr '\\n' ' '", "[]\n1 2 3" },
            new[] { "echo a | cut -f 99999999999999999999; echo $?", "2" },
            new[] { "cal foo; echo $?", "1" },
            new[] { "printf '' | xargs echo hi; x=$(printf '' | xargs -r echo no); echo \"[$x]\"", "hi\n[]" },
            new[] { "cd /data; find . -maxdepth 1 -name nothing-here -exec echo pre-{} +; echo $?", "1" },
            new[] { "x=$(printf '%1000000s' a); y=$x$x$x$x$x$x$x$x$x$x; echo ${#y}", "more than 16 MB" },
        };
        var sh = NewShell();
        var bad = new List<string>();
        Exception? died = null;
        var th = new Thread(() =>
        {
            try
            {
                foreach (var cs in cases)
                {
                    sh.TestShellReset();
                    string got;
                    try { got = sh.TestShell(cs[0], out _).Trim(); }
                    catch (Exception e) when (e is not OutOfMemoryException) { got = "threw " + e.GetType().Name + ": " + e.Message; }
                    bool ok = cs[1].Contains('\n', StringComparison.Ordinal) || char.IsDigit(cs[1][0]) ? got.EndsWith(cs[1], StringComparison.Ordinal) : got.Contains(cs[1], StringComparison.Ordinal);
                    if (!ok) bad.Add("\"" + (cs[0].Length > 60 ? cs[0][..60] + "..." : cs[0]) + "\" gave \"" + (got.Length > 160 ? got[..160] + "..." : got).Replace("\n", "\\n", StringComparison.Ordinal) + "\"");
                }
            }
            catch (Exception e) { died = e; }
        }, 1024 * 1024) { IsBackground = true };
        th.Start();
        Assert.True(th.Join(TimeSpan.FromSeconds(90)), "the cases didn't finish in 90 s");
        Assert.Null(died);
        Assert.Empty(bad);
    }

    [Fact]
    public void Sed_i_never_writes_through_a_hard_link_planted_at_its_temp_name()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sh = NewShell();
        Directory.CreateDirectory(_scratch);
        string victim = Path.Combine(_outside, "victim.txt"), dfile = Path.Combine(_scratch, "sedi.txt"), side = dfile + ".veraxfer-shell-save";
        File.WriteAllText(victim, "outside\n");
        File.WriteAllText(dfile, "hi\n");
        using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /H \"" + side + "\" \"" + victim + "\"") { UseShellExecute = false, CreateNoWindow = true }))
            p!.WaitForExit(5000);
        if (!File.Exists(side)) return;
        sh.TestShell("cd /data; sed -i s/hi/yo/ sedi.txt", out _);
        Assert.Equal("outside\n", File.ReadAllText(victim));
    }

    [Fact]
    public void Copied_prompts_and_placeholders_are_not_run_and_secrets_are_masked()
    {
        foreach (var (line, want) in new[] { ("user@host:~$ ls -l", "ls -l"), ("[me@box tmp]$ cat f", "cat f"), ("PS C:\\Users\\me> dir", "dir"), ("C:\\x>ping 1.1.1.1", "ping 1.1.1.1"), ("A:node1# show router interface", "show router interface"), ("$ grep x f", "grep x f") })
            Assert.Equal(want, Shell.CopiedPrompt(line, out _));
        foreach (var ok in new[] { "ls -l", "echo $HOME", "grep -E 'a|b' f > out.txt", "cd ..", "x=1; echo $x" })
            Assert.Null(Shell.CopiedPrompt(ok, out _));
        Assert.NotNull(Shell.CopiedPrompt("grep error ...", out var why));
        Assert.NotEmpty(why);
        Assert.NotNull(Shell.CopiedPrompt("cat <file>", out _));
        string red = Shell.Redact("password \"Secr3t!\"\nsnmp community public\nconfigure system security user admin password \"$2y$10$abcdefghijkl\" hash2\nauthentication-key \"xyz\"\nhostname r1", out int hits);
        foreach (var leak in new[] { "Secr3t", "public", "abcdefghijkl", "xyz" }) Assert.DoesNotContain(leak, red, StringComparison.Ordinal);
        Assert.Contains("hostname r1", red, StringComparison.Ordinal);
        Assert.True(hits >= 4);
        red = Shell.Redact("enable secret 5 $1$mERr$hx5rVt7rPNoS4wqbXKX7m0\nusername bob privilege 15 password 7 0822455D0A16\ntacacs-server key 7 060506324F41\nradius-server host 10.0.0.5 key cisco123\n ip ospf message-digest-key 1 md5 7 13061E010803\nhostname r2", out _);
        foreach (var leak in new[] { "hx5rVt7rPNoS4wqbXKX7m0", "0822455D0A16", "060506324F41", "cisco123", "13061E010803" }) Assert.DoesNotContain(leak, red, StringComparison.Ordinal);
        Assert.Contains("hostname r2", red, StringComparison.Ordinal);
        Assert.Contains("username bob", red, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", Shell.Mask("curl -u admin:hunter2 https://x"), StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", Shell.Mask("TOKEN=abc123 ls"), StringComparison.Ordinal);
        Assert.Equal("a\tb\n", Shell.Scrub("\u001b[31ma\u001b[0m\tb\u0007\n"));
    }

    [Fact]
    public void A_failed_command_writes_no_empty_file_and_sort_f_into_f_keeps_what_it_read_and_output_is_coloured()
    {
        var sh = NewShell();
        string f1 = Path.Combine(_scratch, "fail.txt"), f2 = Path.Combine(_scratch, "ok.txt");
        string o = sh.TestShell("cat /data/no-such-file-here > /data/fail.txt", out int ex);
        Assert.NotEqual(0, ex);
        Assert.False(File.Exists(f1));
        Assert.Contains("nothing written", o, StringComparison.Ordinal);
        sh.TestShell("echo b > /data/ok.txt; echo a >> /data/ok.txt; sort /data/ok.txt > /data/ok.txt", out _);
        Assert.Equal("a\nb\n", File.ReadAllText(f2).Replace("\r", "", StringComparison.Ordinal));
        var hl = Shell.Highlight("12:01:02 ping 10.0.0.1 failed after 12 ms");
        Assert.NotNull(hl);
        Assert.True(hl!.Count >= 6 && hl.Select(z => z.Color).Distinct().Count() >= 4);
        Assert.Null(Shell.Highlight("nothing to colour here"));
    }

    // ================================================================ the language

    [Fact]
    public void Pipes_redirects_globs_variables_and_exit_status()
    {
        var sh = NewShell();
        var (ex, o) = Run(sh, "printf 'b\\na\\nc\\n' | sort | head -2");
        Assert.Equal(0, ex);
        Assert.Equal("a\nb\n", o);
        Assert.Equal("x=hello world\n", Run(sh, "x='hello world'; echo \"x=$x\"").Out);
        Assert.Equal("3\n", Run(sh, "echo $((1 + 2))").Out);
        Assert.Equal("1\n0\n", Run(sh, "false; echo $?; true; echo $?").Out);
        Assert.Equal("ok\n", Run(sh, "false || echo ok; true || echo no").Out);
        Assert.Equal("a.txt b.txt\n", Run(sh, "cd /data; touch a.txt b.txt c.log; echo *.txt").Out);
        Run(sh, "cd /data; echo one > r.txt; echo two >> r.txt; ls nothere 2>/dev/null; echo three 2> e.txt");
        Assert.Equal("one\ntwo\n", File.ReadAllText(Path.Combine(_scratch, "r.txt")).Replace("\r", "", StringComparison.Ordinal));
        Assert.Equal("2\n", Run(sh, "cd /data; wc -l < r.txt").Out);
        Assert.Equal("HI\n", Run(sh, "tr a-z A-Z <<< hi").Out);
        Assert.Equal("1 2 3\n", Run(sh, "echo {1..3}").Out);
        Assert.Equal("def\n", Run(sh, "unset q; echo ${q:-def}").Out);
        Assert.Equal("/data\n", Run(sh, "pwd -L").Out);
        Assert.Equal("3\n", Run(sh, "a=(x y z); echo ${#a[@]}").Out);
        Assert.Equal("dog\n", Run(sh, "y=$(echo dog); echo $y").Out);
    }

    [Fact]
    public void Functions_if_for_while_case()
    {
        var sh = NewShell();
        Assert.Equal("1 2 3 \n", Run(sh, "for i in 1 2 3; do printf '%s ' $i; done; echo").Out);
        Assert.Equal("3\n", Run(sh, "n=0; while [ $n -lt 3 ]; do n=$((n+1)); done; echo $n").Out);
        Assert.Equal("big\n", Run(sh, "x=7; if [ $x -gt 5 ]; then echo big; elif [ $x -gt 2 ]; then echo mid; else echo small; fi").Out);
        Assert.Equal("hi bob\n", Run(sh, "greet() { local who=$1; echo \"hi $who\"; }; greet bob").Out);
        Assert.Equal("4\n", Run(sh, "f() { return 4; }; f; echo $?").Out);
        Assert.Equal("text\n", Run(sh, "case readme.txt in *.sh) echo script;; *.txt) echo text;; esac").Out);
        Assert.Equal("0\n", Run(sh, "[[ abc == a* ]]; echo $?").Out);
        Assert.Equal("2\n", Run(sh, "for i in 1 2 3; do if [ $i = 2 ]; then echo $i; break; fi; done").Out);
        Run(sh, "cd /data; printf 'echo from script $1\\n' > s.sh");
        Assert.Equal("from script x\n", Run(sh, "cd /data; ./s.sh x").Out);
        Assert.Equal("from script y\n", Run(sh, "source /data/s.sh y").Out);
    }

    [Fact]
    public void Background_jobs_run_and_are_listed_when_done()
    {
        var sh = NewShell();
        var s = new Screen();
        Assert.Equal(0, sh.Run("sleep 0.3 &", s, default));
        Assert.Contains("[1] started", s.Text, StringComparison.Ordinal);
        Assert.Contains(sh.Jobs, j => j.Id == 1 && !j.Done);
        Assert.Equal(0, sh.Run("wait", s, default));
        var sw = Stopwatch.StartNew();
        while (!sh.Jobs.Any(j => j.Id == 1 && j.Done) && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
        Assert.Contains(sh.Jobs, j => j.Id == 1 && j.Done && j.Exit == 0);
        var (ex, _) = Run(sh, "false & wait %2; echo $?");
        Assert.Equal(0, ex);
    }

    [Fact]
    public void A_single_command_in_the_background_really_runs()
    {
        var sh = NewShell();
        var s = new Screen();
        Assert.Equal(0, sh.Run("echo made > /data/bg.txt &", s, default));
        Assert.Equal(0, sh.Run("echo jobout &", s, default));
        Assert.Equal(0, sh.Run("wait", s, default));
        Assert.Equal("made\n", File.ReadAllText(Path.Combine(_scratch, "bg.txt")).Replace("\r", "", StringComparison.Ordinal));
        var sw = Stopwatch.StartNew();
        while (!s.Text.Contains("jobout", StringComparison.Ordinal) && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
        Assert.Contains("jobout", s.Text, StringComparison.Ordinal);
        var fresh = NewShell();
        Assert.Equal(1, fresh.Run("false & wait %1", new Screen(), default));
    }

    [Fact]
    public void Closing_the_Terminal_stops_its_background_jobs_and_they_say_nothing_after()
    {
        var sh = NewShell();
        var s = new Screen();
        Assert.Equal(0, sh.Run("sleep 30 &", s, default));
        sh.Dispose();
        var sw = Stopwatch.StartNew();
        while (!sh.Jobs.Any(j => j.Done) && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
        Assert.Contains(sh.Jobs, j => j.Id == 1 && j.Done && j.Exit == 130);
        Thread.Sleep(200);
        Assert.DoesNotContain("done (exit", s.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sum_too_big_is_that_command_s_error_never_the_app_s()
    {
        var sh = NewShell();
        foreach (var line in new[]
        {
            "echo $(( 0x8000000000000000 / -1 ))", "echo $(( 0x8000000000000000 % -1 ))", "x=-9223372036854775808; echo $((x / -1))",
            "x=-9223372036854775808; echo $((x /= -1))", "for i in $(( 0x8000000000000000 / -1 )); do echo $i; done",
            "case $(( 0x8000000000000000 / -1 )) in *) echo in;; esac", "{ echo hi; } > /data/$(( 0x8000000000000000 % -1 ))",
        })
        {
            var (ex, o) = Run(sh, line);
            Assert.True(ex is 1 or 2, line + " -> " + ex);
            Assert.Contains("too big", o, StringComparison.Ordinal);
        }
        Assert.Equal("ok\n", Run(sh, "echo ok").Out);
        Assert.Equal("-4\n", Run(sh, "echo $(( -9 / 2 ))").Out);
    }

    [Fact]
    public void Prefix_and_suffix_cuts_take_the_shortest_or_longest_match_at_once()
    {
        var sh = NewShell();
        Assert.Equal("b.c.d|d|a.b.c|a|a.b.c.d|a.b.c.d\n", Run(sh, "x=a.b.c.d; echo \"${x#*.}|${x##*.}|${x%.*}|${x%%.*}|${x#z*}|${x%z}\"").Out);
        Assert.Equal("dir/sub|file.tar.gz|file|tar.gz\n", Run(sh, "p=dir/sub/file.tar.gz; f=${p##*/}; echo \"${p%/*}|$f|${f%%.*}|${f#*.}\"").Out);
        var sw = Stopwatch.StartNew();
        Assert.Equal("200000 0\n", Run(sh, "x=$(printf '%200000s' ''); y=${x%%a*}; z=${x##* }; echo ${#y} ${#z}").Out);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), sw.Elapsed.ToString());
    }

    [Fact]
    public void Tilde_is_downloads_clear_and_less_work_and_printf_star_takes_negatives()
    {
        var sh = NewShell();
        File.WriteAllText(Path.Combine(_downloads, "t.txt"), "tilde\n");
        Assert.Equal("/downloads /downloads/t.txt\n", Run(sh, "echo ~ ~/t.txt").Out);
        Assert.Equal("tilde\n", Run(sh, "cd /data; cat ~/t.txt").Out);
        Assert.Equal("/downloads\n", Run(sh, "cd /data; cd ~; pwd -L").Out);
        Assert.Equal("/downloads/x\n", Run(sh, "p=~/x; echo $p").Out);
        Assert.Contains("HOME=/downloads", Run(sh, "env").Out, StringComparison.Ordinal);
        var s = new Screen();
        Assert.Equal(0, sh.Run("clear; cls", s, default));
        Assert.Equal(2, s.Cleared);
        Assert.Equal("tilde\ntilde\n", Run(sh, "less t.txt; more t.txt").Out);
        Assert.Equal("[ab   ]|1.000000|[  ab]\n", Run(sh, "printf '[%*s]|%.*f|[%*s]\\n' -5 ab -5 1 4 ab").Out);
    }

    [Fact]
    public void Read_t_lets_the_question_go_when_the_time_is_up()
    {
        var sh = NewShell();
        var s = new Screen { Answer = "late", AnswerAfterMs = 20000 };
        var sw = Stopwatch.StartNew();
        Assert.Equal(0, sh.Run("read -t 0.3 x; echo \"rc=$? x=[$x]\"", s, default));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), sw.Elapsed.ToString());
        Assert.True(s.AskCancelled);
        Assert.Contains("rc=142 x=[]", s.Text, StringComparison.Ordinal);
        var quick = new Screen { Answer = "now", AnswerAfterMs = 0 };
        Assert.Equal(0, sh.Run("read -t 5 x; echo \"x=$x\"", quick, default));
        Assert.Contains("x=now", quick.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Split_b_cuts_by_bytes()
    {
        var sh = NewShell();
        File.WriteAllText(Path.Combine(_scratch, "sp.bin"), "abcdefghij");
        var (ex, o) = Run(sh, "cd /data; split -b 4 sp.bin part");
        Assert.True(ex == 0, o);
        Assert.Equal("abcd", File.ReadAllText(Path.Combine(_scratch, "partaa")));
        Assert.Equal("efgh", File.ReadAllText(Path.Combine(_scratch, "partab")));
        Assert.Equal("ij", File.ReadAllText(Path.Combine(_scratch, "partac")));
        Assert.Equal(0, Run(sh, "cd /data; split -b 1K sp.bin k").Exit);
        Assert.Equal("abcdefghij", File.ReadAllText(Path.Combine(_scratch, "kaa")));
        Assert.Equal(2, Run(sh, "cd /data; split -b 0 sp.bin z").Exit);
        Assert.Equal(2, Run(sh, "cd /data; split -b 4X sp.bin z").Exit);
    }

    [Fact]
    public void The_download_folder_is_followed_when_VeraXfer_s_setting_changes()
    {
        var folder = _downloads;
        var other = Path.Combine(_dir, "Other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "moved.txt"), "new place\n");
        var d = Desk();
        var sh = new Shell(new ShellHost { DownloadFolder = () => folder, ScratchFolder = _scratch, Call = d.CallAsync });
        Assert.NotEqual(0, Run(sh, "cat /downloads/moved.txt").Exit);
        folder = other;
        Assert.Equal("new place\n", Run(sh, "cat /downloads/moved.txt").Out);
        Assert.Contains(other, Run(sh, "where").Out, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ctrl_C_stops_parallel_xargs_find_exec_watch_and_a_slow_VeraXfer_list()
    {
        var sh = NewShell();
        foreach (var line in new[] { "parallel sleep {} ::: 30 30 30", "seq 1 5 | xargs -n 1 sleep", "cd /data; find . -maxdepth 0 -exec sleep 30 \\;", "watch -n 1 echo hi" })
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var sw = Stopwatch.StartNew();
            var (ex, o) = Run(sh, line, cts.Token);
            Assert.True(ex == 130, line + " -> " + ex + ": " + o);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), line + " took " + sw.Elapsed);
        }
        var slow = new Shell(new ShellHost
        {
            DownloadFolder = () => _downloads, ScratchFolder = _scratch,
            Call = async (_, _, ct) => { await Task.Delay(TimeSpan.FromSeconds(60), ct); return AgentResult.Fail("late"); },
        });
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400)))
        {
            var sw = Stopwatch.StartNew();
            Assert.NotEqual(0, Run(slow, "ls /transfers", cts.Token).Exit);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "ls /transfers took " + sw.Elapsed);
        }
    }

    [Fact]
    public void Redirects_in_order_here_documents_with_tabs_and_here_strings_with_variables()
    {
        var sh = NewShell();
        var (_, o) = Run(sh, "ls /data/nothere 2>&1 > /data/order1.txt");
        Assert.Contains("nothere", o, StringComparison.Ordinal);
        var f1 = Path.Combine(_scratch, "order1.txt");
        Assert.True(!File.Exists(f1) || !File.ReadAllText(f1).Contains("nothere", StringComparison.Ordinal));
        (_, o) = Run(sh, "ls /data/nothere > /data/order2.txt 2>&1");
        Assert.DoesNotContain("nothere", o, StringComparison.Ordinal);
        Assert.Contains("nothere", File.ReadAllText(Path.Combine(_scratch, "order2.txt")), StringComparison.Ordinal);
        Assert.Equal("one\ntwo\n  three\n", Run(sh, "cat <<-EOF\n\tone\n\t\ttwo\n\t  three\n\tEOF").Out);
        Assert.Equal("hello world 3\n", Run(sh, "x=world; cat <<< \"hello $x $((1+2))\"").Out);
        Assert.Equal("$x\n", Run(sh, "x=world; cat <<< '$x'").Out);
    }

    [Fact]
    public void Awk_sed_jq_basics()
    {
        var sh = NewShell();
        Assert.Equal("6\n", Run(sh, "printf '1 a\\n2 b\\n3 c\\n' | awk '{s += $1} END {print s}'").Out);
        Assert.Equal("b\n", Run(sh, "echo a,b,c | awk -F, '{print $2}'").Out);
        Assert.Equal("hello there\n", Run(sh, "echo hello world | sed 's/world/there/'").Out);
        Assert.Equal("2\n", Run(sh, "printf '1\\n2\\n3\\n' | sed -n 2p").Out);
        Assert.Equal("Running\n", Run(sh, "echo '{\"state\":\"Running\",\"n\":[1,2]}' | jq -r .state").Out);
        Assert.Equal("2\n", Run(sh, "echo '{\"n\":[1,2]}' | jq '.n | length'").Out);
        Assert.Equal("b\n", Run(sh, "echo a:b | cut -d: -f2").Out);
    }

    [Fact]
    public void Ctrl_C_stops_an_endless_loop()
    {
        var sh = NewShell();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var sw = Stopwatch.StartNew();
        var (ex, _) = Run(sh, "while true; do sleep 0.05; done", cts.Token);
        Assert.Equal(130, ex);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), sw.Elapsed.ToString());
        Assert.Equal(130, Run(sh, "while true; do :; done", new CancellationToken(true)).Exit);
    }

    [Fact]
    public void Headless_has_a_time_limit_asks_nobody_and_can_be_kept_from_writing()
    {
        var sh = NewShell(headless: true, limit: TimeSpan.FromMilliseconds(500));
        var s = new Screen { Answer = "y" };
        Assert.Equal(130, sh.Run("while true; do sleep 0.05; done", s, default));
        Assert.Equal(0, s.Asked);
        Assert.NotEqual(0, sh.Run("watch ls", s, default));
        Assert.NotEqual(0, sh.Run("sleep 1 &", s, default));
        var ro = NewShell(headless: true, mayAct: false);
        var (ex, o) = Run(ro, "echo x > /data/ro.txt");
        Assert.NotEqual(0, ex);
        Assert.False(File.Exists(Path.Combine(_scratch, "ro.txt")));
        Assert.NotEqual(0, Run(ro, "download https://example.com/a.zip").Exit);
        Assert.Empty(_manager.Jobs);
        Assert.Contains("not run", o + Run(ro, "rm /data/x").Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_asks_the_screen_and_a_prompt_follows_cd()
    {
        var sh = NewShell(desk: null);
        Assert.Equal("you@veraxfer:/downloads$ ", sh.PromptText);
        Assert.Equal("/downloads", sh.Cwd);
        var s = new Screen { Answer = "Ada" };
        Assert.Equal(0, sh.Run("read -p 'name? ' n; echo \"hi $n\"", s, default));
        Assert.Contains("hi Ada", s.Text, StringComparison.Ordinal);
        Assert.Equal(1, s.Asked);
        Run(sh, "cd /data");
        Assert.Equal("/data", sh.Cwd);
        Assert.Equal("you@veraxfer:/data$ ", sh.PromptText);
        Run(sh, "clear");
    }

    [Fact]
    public void Tab_completes_commands_and_names()
    {
        var sh = NewShell();
        File.WriteAllText(Path.Combine(_downloads, "report.pdf"), "x");
        Directory.CreateDirectory(Path.Combine(_downloads, "reports"));
        Assert.Contains("download", sh.Complete("downl", 5));
        Assert.Contains("grep", sh.Complete("cat x | gre", 11));
        var names = sh.Complete("cat rep", 7);
        Assert.Contains("report.pdf", names);
        Assert.Contains("reports/", names);
        Assert.Contains("/transfers/", sh.Complete("ls /tr", 6));
    }

    [Fact]
    public void Rm_r_removes_only_empty_folders_as_VeraXfer_never_deletes_recursively()
    {
        var sh = NewShell();
        Run(sh, "mkdir -p /data/keep/sub; echo x > /data/keep/sub/f.txt; mkdir /data/empty");
        var (ex, o) = Run(sh, "rm -rf /data/keep");
        Assert.Equal(1, ex);
        Assert.Contains("isn't empty", o, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_scratch, "keep", "sub", "f.txt")));
        Assert.Equal(0, Run(sh, "rm -rf /data/empty").Exit);
        Assert.False(Directory.Exists(Path.Combine(_scratch, "empty")));
        Assert.Equal(0, Run(sh, "rm -f /data/keep/sub/f.txt && rm -rf /data/keep/sub && rmdir /data/keep").Exit);
        Assert.False(Directory.Exists(Path.Combine(_scratch, "keep")));
    }

    // ================================================================ the fence: /downloads and /data only

    [Fact]
    public void No_path_leaves_downloads_or_data()
    {
        var sh = NewShell();
        File.WriteAllText(Path.Combine(_downloads, "in.txt"), "inside\n");
        Assert.Equal("inside\n", Run(sh, "cat in.txt").Out);
        Assert.Equal("/\n", Run(sh, "cd ../../..; pwd").Out);
        foreach (var line in new[]
        {
            "cat ../outside/secret.txt", "cat /downloads/../../outside/secret.txt", "cat " + Path.Combine(_outside, "secret.txt"),
            "cat '" + Path.Combine(_outside, "secret.txt") + "'", "cat /downloads/C:/Windows/win.ini", "cat \"/downloads/.. /outside/secret.txt\"",
            "cat //server/share/x", "ls " + _outside, "cp " + Path.Combine(_outside, "secret.txt") + " /data/",
        })
        {
            var (ex, o) = Run(sh, line);
            Assert.True(ex != 0, line + " -> exit 0");
            Assert.DoesNotContain("TOPSECRET", o, StringComparison.Ordinal);
        }
        foreach (var line in new[] { "echo x > ../x.txt", "echo x > " + Path.Combine(_outside, "w.txt"), "touch \"/data/.. /w.txt\"", "cp in.txt " + _outside, "mkdir " + Path.Combine(_outside, "d"), "echo x > /data/C:/w.txt" })
            Assert.True(Run(sh, line).Exit != 0, line);
        Assert.Equal(new[] { "secret.txt" }, Directory.GetFiles(_outside).Select(Path.GetFileName).ToArray());
        Assert.False(File.Exists(Path.Combine(_dir, "x.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "w.txt")));
        /* a name Windows trims (".. ", "x.") is never a way to the top folder itself */
        File.WriteAllText(Path.Combine(_downloads, "stay.txt"), "stay\n");
        foreach (var line in new[] { "mv \"/downloads/.. \" /data/dl", "mv \"/downloads/. \" /data/dl2", "rmdir \"/data/.. \"", "rm -r \"/data/. \"", "cat \"/downloads/stay.txt.\"", "mv /downloads /data/dl3", "rmdir /data", "cd /data; mv ../downloads /data/dl4" })
            Assert.True(Run(sh, line).Exit != 0, line);
        Assert.True(File.Exists(Path.Combine(_downloads, "stay.txt")));
        Assert.True(Directory.Exists(_scratch));
        /* a Windows path inside the download folder is that folder */
        if (OperatingSystem.IsWindows()) Assert.Equal("inside\n", Run(sh, "cat '" + Path.Combine(_downloads, "in.txt") + "'").Out);
    }

    [Fact]
    public void A_link_out_of_the_folders_is_never_followed()
    {
        var sh = NewShell();
        string link = Path.Combine(_downloads, "way-out");
        if (OperatingSystem.IsWindows())
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + link + "\" \"" + _outside + "\"") { UseShellExecute = false, CreateNoWindow = true });
            p!.WaitForExit(5000);
        }
        else Directory.CreateSymbolicLink(link, _outside);
        if (!Directory.Exists(link)) return;
        Assert.NotEqual(0, Run(sh, "cat way-out/secret.txt").Exit);
        Assert.NotEqual(0, Run(sh, "echo x > way-out/new.txt").Exit);
        Assert.NotEqual(0, Run(sh, "cd way-out").Exit);
        Assert.NotEqual(0, Run(sh, "rm -rf way-out/secret.txt").Exit);
        Assert.False(File.Exists(Path.Combine(_outside, "new.txt")));
        Assert.True(File.Exists(Path.Combine(_outside, "secret.txt")));
    }

    [Fact]
    public void Cp_r_never_copies_through_a_file_link()
    {
        var sh = NewShell();
        var src = Path.Combine(_scratch, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "plain.txt"), "plain\n");
        try { File.CreateSymbolicLink(Path.Combine(src, "leak.txt"), Path.Combine(_outside, "secret.txt")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var (ex, o) = Run(sh, "cp -r /data/src /data/dst");
        Assert.True(ex == 0, o);
        Assert.Contains("skipped 1 link", o, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_scratch, "dst", "plain.txt")));
        Assert.False(File.Exists(Path.Combine(_scratch, "dst", "leak.txt")));
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(_scratch, "dst")), f => File.ReadAllText(f).Contains("TOPSECRET", StringComparison.Ordinal));
    }

    [Fact]
    public void Upload_and_verify_take_only_files_in_downloads()
    {
        var sh = NewShell();
        File.WriteAllText(Path.Combine(_scratch, "here.txt"), "x");
        var (ex, o) = Run(sh, "verify /data/here.txt");
        Assert.Equal(VxCommands.Failed, ex);
        Assert.Contains("only files in /downloads", o, StringComparison.Ordinal);
        (ex, o) = Run(sh, "upload /data/here.txt --server box");
        Assert.Equal(VxCommands.Failed, ex);
        Assert.Contains("only files in /downloads", o, StringComparison.Ordinal);
        Assert.Empty(_manager.Jobs);
    }

    [WindowsFact]
    public void A_name_typed_in_another_case_is_found_and_keeps_the_disk_s_case()
    {
        var sh = NewShell();
        Directory.CreateDirectory(Path.Combine(_scratch, "Docs"));
        Assert.Equal("/data/Docs\n", Run(sh, "cd /data/docs; pwd -L").Out);
        File.WriteAllText(Path.Combine(_scratch, "Mixed.TXT"), "m");
        Run(sh, "mkdir -p /data/into; cp /data/mixed.txt /data/into/");
        Assert.Equal(new[] { "Mixed.TXT" }, Directory.GetFiles(Path.Combine(_scratch, "into")).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void Transfers_servers_and_history_are_read_only()
    {
        var sh = NewShell();
        foreach (var line in new[] { "echo x > /transfers/x", "mkdir /servers/new", "touch /history/a", "rm /transfers/x", "cp /data/x /servers/", "cd /data; echo hi > f.txt; mv f.txt /transfers/" })
            Assert.True(Run(sh, line).Exit != 0, line);
        Assert.Equal("downloads,data,transfers,servers,history", Lines(Run(sh, "ls / | awk '{print $1}' | tr -d /").Out));
    }

    // ================================================================ what a line needs

    [Theory]
    [InlineData("ls -l", ShellNeed.Look)]
    [InlineData("cat x | grep y | sort", ShellNeed.Look)]
    [InlineData("queue", ShellNeed.Look)]
    [InlineData("vxcli status", ShellNeed.Look)]
    [InlineData("veraxfer status", ShellNeed.Look)]
    [InlineData("veraxfer deliver https://example.com/a.zip --server box --sha256 x", ShellNeed.Act)]
    [InlineData("servers --json | jq .", ShellNeed.Look)]
    [InlineData("call list_servers", ShellNeed.Look)]
    [InlineData("echo x > f", ShellNeed.Act)]
    [InlineData("echo x > /dev/null", ShellNeed.Look)]
    [InlineData("rm f", ShellNeed.Act)]
    [InlineData("sed -i s/a/b/ f", ShellNeed.Act)]
    [InlineData("download https://example.com/a.zip", ShellNeed.Act)]
    [InlineData("vxcli deliver https://example.com/a.zip --server box", ShellNeed.Act)]
    [InlineData("pause 0d7c", ShellNeed.Act)]
    [InlineData("limit off", ShellNeed.Act)]
    [InlineData("call download --args '{}'", ShellNeed.Act)]
    [InlineData("f() { rm x; }; f", ShellNeed.Act)]
    [InlineData("x=$(rm a)", ShellNeed.Act)]
    [InlineData("./script.sh", ShellNeed.Act)]
    [InlineData("sleep 1 &", ShellNeed.Act)]
    [InlineData("sed -ni s/a/b/ f", ShellNeed.Act)]
    [InlineData("sed -Ei s/a/b/ f", ShellNeed.Act)]
    [InlineData("sed -i.orig.bak s/a/b/ f", ShellNeed.Act)]
    [InlineData("sed -n p f", ShellNeed.Look)]
    [InlineData("find . -exec rm -f {} \\;", ShellNeed.Act)]
    [InlineData("find . -execdir rm {} +", ShellNeed.Act)]
    [InlineData("find . -name '*.log' -delete", ShellNeed.Act)]
    [InlineData("find . -name '*.log' -exec wc -l {} +", ShellNeed.Look)]
    [InlineData("ls | xargs -I {} rm {}", ShellNeed.Act)]
    [InlineData("echo a,b | xargs -d , rm", ShellNeed.Act)]
    [InlineData("ls | xargs -n 1 echo", ShellNeed.Look)]
    [InlineData("$(echo rm) -f /data/x", ShellNeed.Act)]
    [InlineData("alias z='rm f'; z", ShellNeed.Act)]
    [InlineData("alias l='ls -l'; l", ShellNeed.Look)]
    [InlineData("eval ls", ShellNeed.Act)]
    public void Needs_of_a_line(string line, ShellNeed want) => Assert.Equal(want, Shell.NeedsOf(line));

    // ================================================================ VeraXfer's commands, against a real AgentDesk

    [Fact]
    public void Every_shared_command_is_a_working_shell_command()
    {
        var sh = NewShell();
        Assert.Contains("verify", VxCommands.Help.Keys);
        foreach (var key in VxCommands.Help.Keys)
        {
            Assert.NotEmpty(Shell.Help(key));
            var (ex, o) = Run(sh, key + " --json");
            Assert.True(ex != 127 && !o.Contains("command not found", StringComparison.Ordinal), key + ": " + o);
            var (ex2, o2) = Run(sh, "vxcli " + key + " --json");
            Assert.True(ex2 != 127 && !o2.Contains("command not found", StringComparison.Ordinal), "vxcli " + key + ": " + o2);
        }
        Assert.Contains("queue", Shell.Help(null), StringComparison.Ordinal);
        Assert.DoesNotContain("may ask you first", Shell.Help(null), StringComparison.Ordinal);
        Assert.Equal(0, Run(sh, "help grep").Exit);
        Assert.Equal(0, Run(sh, "man awk").Exit);
    }

    [Fact]
    public void Queue_servers_status_and_the_virtual_folders_come_from_AgentDesk()
    {
        var sh = NewShell();
        var (ex, o) = Run(sh, "servers");
        Assert.Equal(0, ex);
        Assert.Contains("box\t", o, StringComparison.Ordinal);
        Assert.Contains("box.example", o, StringComparison.Ordinal);
        Assert.DoesNotContain("assword", o, StringComparison.Ordinal);
        Assert.Equal("box\n", Run(sh, "servers --json | jq -r '.[0].name'").Out);
        Assert.Contains("box", Run(sh, "ls /servers").Out, StringComparison.Ordinal);
        Assert.Contains("box.example", Run(sh, "cat /servers/box").Out, StringComparison.Ordinal);
        Assert.Equal(0, Run(sh, "queue").Exit);
        (ex, o) = Run(sh, "status");
        Assert.Equal(0, ex);
        Assert.Contains("Nothing is running", o, StringComparison.Ordinal);
        Assert.Equal(0, Run(sh, "history").Exit);
        Assert.Equal(0, Run(sh, "cat /history | jq length").Exit);
        Assert.Equal(0, Run(sh, "diagnose --json | jq .running").Exit);
        Assert.Contains("list_transfers", Run(sh, "tools").Out, StringComparison.Ordinal);
    }

    [Fact]
    public void A_download_reaches_AgentDesk_and_shows_in_queue_and_transfers()
    {
        var sh = NewShell();
        var (ex, o) = Run(sh, "download https://example.com/files/a.zip --sha256 " + new string('a', 64) + " --json");
        Assert.True(ex == 0, o);
        var job = Assert.Single(_manager.Jobs);
        _manager.Pause(job);
        Assert.Equal(_downloads, job.Request!.OutputFolder);
        var id = job.Id.ToString();
        Assert.Contains(id, o, StringComparison.Ordinal);
        Assert.Contains(id, Run(sh, "queue").Out, StringComparison.Ordinal);
        Assert.Contains(id, Run(sh, "ls /transfers").Out, StringComparison.Ordinal);
        Assert.Equal("a.zip\n", Run(sh, "cat /transfers/" + id + " | jq -r .file").Out);
        Assert.Contains("a.zip", Run(sh, "status " + id).Out, StringComparison.Ordinal);
        Assert.Equal(0, Run(sh, "vxcli cancel " + id).Exit);
        Assert.DoesNotContain(_manager.Jobs, j => !j.Removed);
        Assert.NotEqual(0, Run(sh, "cat /transfers/" + id).Exit);
    }

    [Fact]
    public void Usage_errors_and_refusals_have_vxcli_s_exit_codes()
    {
        var sh = NewShell();
        Assert.Equal(2, Run(sh, "deliver https://example.com/a.zip").Exit);
        Assert.Equal(2, Run(sh, "vxcli deliver https://example.com/a.zip").Exit);
        /* delivering needs the SHA-256 (AgentDesk refuses it otherwise): a usage error before anything is asked */
        var (dx, dout) = Run(sh, "deliver https://example.com/a.zip --server box");
        Assert.Equal(2, dx);
        Assert.Contains("--sha256", dout, StringComparison.Ordinal);
        Assert.Equal(2, Run(sh, "download https://example.com/a.zip --server box").Exit);
        Assert.Equal(2, Run(sh, "download").Exit);
        Assert.Equal(2, Run(sh, "limit fast").Exit);
        Assert.Equal(2, Run(sh, "retry").Exit);
        Assert.Equal(2, Run(sh, "queue --bogus").Exit);
        Assert.Empty(_manager.Jobs);
        var look = NewShell(Desk(AgentLevel.Look));
        var s = new Screen();
        Assert.Equal(10, look.Run("download https://example.com/a.zip", s, default));
        Assert.Contains(s.Parts, p => p.Color == ShellColor.Red && p.Text.Contains("look only", StringComparison.Ordinal));
        Assert.Equal(10, Run(NewShell(Desk(AgentLevel.Off)), "queue").Exit);
        Assert.Equal(1, Run(sh, "status 00000000-0000-0000-0000-000000000000").Exit);
        Assert.Empty(_manager.Jobs);
    }

    [Fact]
    public async Task Download_wait_follows_to_the_end_and_verify_checks_the_file()
    {
        var body = Encoding.UTF8.GetBytes("shell file");
        var (listener, prefix) = TestHttp.Start(45000, 46000);
        using var serving = listener;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch (Exception) { return; }
                ctx.Response.ContentLength64 = body.Length;
                try { await ctx.Response.OutputStream.WriteAsync(body); } catch (Exception) { }
                ctx.Response.Close();
            }
        });
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant();
        var sh = NewShell();
        var (ex, o) = Run(sh, "download " + prefix + "s/f.bin --sha256 " + sha + " --wait");
        Assert.True(ex == 0, o);
        Assert.Contains("Completed", o, StringComparison.Ordinal);
        Assert.Equal("shell file", File.ReadAllText(Path.Combine(_downloads, "f.bin")));
        (ex, o) = Run(sh, "verify f.bin --sha256 " + sha);
        Assert.True(ex == 0, o);
        Assert.Contains("matches", o, StringComparison.Ordinal);
        Assert.Equal(3, Run(sh, "verify /downloads/f.bin --sha256 " + new string('0', 64)).Exit);
        Assert.Equal(sha + "  f.bin\n", Run(sh, "sha256sum f.bin").Out);
        await Task.CompletedTask;
    }

    [Fact]
    public void Shell_wait_and_vx_wait_are_told_apart()
    {
        var sh = NewShell();
        Assert.Equal(0, Run(sh, "wait").Exit);
        Assert.Equal(127, Run(sh, "wait %9").Exit);
        Assert.Equal(1, Run(sh, "wait 00000000-0000-0000-0000-000000000000").Exit);
    }
}
