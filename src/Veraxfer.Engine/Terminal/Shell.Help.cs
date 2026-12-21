using System.Text;

namespace Veraxfer.Engine.Terminal;

public sealed partial class Shell
{
    // the shell's own commands, one line each: how to use it, what it does
    private static readonly Dictionary<string, string> ShHelp = new(StringComparer.OrdinalIgnoreCase)
    {
        ["help"] = "help [command]  ·  man <command>\n  Everything, or one command.",
        ["man"] = "man <command>\n  What a command does and how to use it.",
        ["ls"] = "ls [-l -a -h -t -S -r -1 -d] [folder]\n  What's here (ll = ls -l). / holds downloads, data, transfers, servers, history.",
        ["cd"] = "cd <folder>  ·  cd -  ·  cd ..  ·  cd ~ (= /downloads)\n  Go to a folder.",
        ["pwd"] = "pwd\n  Where you are, and the real folder behind it.",
        ["tree"] = "tree [folder]\n  What's below, 3 levels.",
        ["cat"] = "cat [-n] <file>...\n  Print files (any size), or what a pipe sends. cat /transfers/<id> gives a transfer as JSON.",
        ["head"] = "head [-n N | -c N] [file]\n  The first lines (or bytes).",
        ["tail"] = "tail [-n N | -n +N | -c N] [file]\n  The last lines (or from line N).",
        ["grep"] = "grep [-i -v -n -c -l -w -x -E -F -P -o -r -A N -B N -C N -m N] <pattern> [file...]\n  Lines that match (egrep, fgrep too).",
        ["sort"] = "sort [-n -g -h -V -r -u -f -s -R -c -t sep -k N[,M][flags]] [file]\n  Lines in order: numbers, sizes (10K 2M), versions (v1.2 v1.10).",
        ["uniq"] = "uniq [-c -d -u -i -f N -s N] [in [out]]\n  Repeated lines once.",
        ["wc"] = "wc [-l -w -c -m -L] [file...]\n  Lines, words, bytes.",
        ["cp"] = "cp [-r] <from>... <to>\n  Copy, inside /downloads and /data.",
        ["mv"] = "mv <from>... <to>\n  Move or rename, inside /downloads and /data.",
        ["mkdir"] = "mkdir [-p] <folder>...\n  Make folders.",
        ["rm"] = "rm [-r -f] <file>...\n  Delete (asks first for a folder). Only inside /downloads and /data.",
        ["rmdir"] = "rmdir <folder>\n  Remove an empty folder.",
        ["touch"] = "touch [-c] <file>...\n  Make an empty file, or set its time to now.",
        ["find"] = "find [folder] [-name x] [-iname x] [-type f|d] [-maxdepth N] [-size +N] [-mtime -N] [-exec cmd {} +]\n  Find files by name, kind, size, age.",
        ["stat"] = "stat <file>\n  A file's size, times and kind.",
        ["echo"] = "echo [-n -e] text\n  Print text.",
        ["printf"] = "printf <format> [args]\n  Formatted text (%s %d %5.2f %x \\n).",
        ["tee"] = "tee [-a] <file>\n  What a pipe sends, to a file and on.",
        ["basename"] = "basename <path> [suffix]  ·  dirname <path>\n  The name, or the folder, of a path.",
        ["realpath"] = "realpath <path>\n  The shell's path and the real one behind it.",
        ["which"] = "which <name>  ·  type <name>\n  What a name is: a command, a function, a keyword.",
        ["df"] = "df [-h -m -T]\n  How full the disks under /downloads and /data are.",
        ["du"] = "du [-s -h -m -d N] [folder]\n  How much a folder holds.",
        ["cut"] = "cut -d sep -f N[,M-K]  ·  cut -c N-M\n  Columns of each line.",
        ["tr"] = "tr [-d -s -c] <set1> [set2]\n  Swap or delete characters.",
        ["sed"] = "sed [-n -E -i] 's/a/b/g; /x/d; 1,5p' [file]\n  Edit lines as they pass (sed -i changes the file).",
        ["awk"] = "awk [-F sep] [-v x=1] 'program' [file]\n  Fields and sums: awk '{print $1}', awk -F, 'NR>1 {s+=$3} END {print s}'.",
        ["xargs"] = "xargs [-n N] [-I {}] [-r] command\n  Each line a pipe sends, as arguments.",
        ["rev"] = "rev [file]\n  Each line backwards.",
        ["nl"] = "nl [file]\n  Number the lines.",
        ["shuf"] = "shuf [-n N] [file]\n  Lines in a random order.",
        ["yes"] = "yes [text]\n  The text again and again (10,000 times at most).",
        ["base64"] = "base64 [-d] [file]\n  Encode or decode.",
        ["sha256sum"] = "sha256sum [-c] <file>...  (md5sum sha1sum sha512sum too)\n  Checksums, or check a list of them.",
        ["watch"] = "watch [-n secs] command\n  Run a command again every few seconds (Ctrl+C stops).",
        ["tac"] = "tac [file]\n  The lines last to first.",
        ["paste"] = "paste [-d sep] [-s] <file>...\n  Join files side by side.",
        ["column"] = "column -t [-s sep]\n  Line up columns.",
        ["fold"] = "fold [-w N] [-s]\n  Wrap long lines.",
        ["comm"] = "comm [-1 -2 -3] <a> <b>\n  Lines only in a, only in b, in both (sorted files).",
        ["diff"] = "diff [-u] <a> <b>\n  How two files differ.",
        ["split"] = "split [-l N | -b N[K|M]] <file> [prefix]\n  Cut a file into parts, by lines or bytes.",
        ["strings"] = "strings [-n N] <file>\n  The readable text in a binary file.",
        ["expr"] = "expr 1 + 2  ·  expr length x\n  Sums and string tests, as words.",
        ["bc"] = "bc [-l]\n  A calculator: echo 'scale=2; 10/3' | bc.",
        ["numfmt"] = "numfmt --to=iec 1048576  ·  --from=iec 1M\n  Numbers as sizes and back.",
        ["xxd"] = "xxd [-c N] [-l N] <file>  ·  hexdump -C  ·  od -c\n  Bytes in hex.",
        ["od"] = "od [-c -x -An] <file>\n  Bytes in octal, hex or characters.",
        ["jq"] = "jq [-r -c] '.x.y[0] | keys | length | select(.a > 1) | map(.b)' [file]\n  Pick from JSON: ls /transfers; cat /transfers/<id> | jq -r .state.",
        ["[["] = "[[ $x == a* ]]  ·  [[ $x =~ ^v[0-9]+ ]]  ·  [[ -f file && -n $y ]]\n  Tests with patterns and regular expressions.",
        ["test"] = "test -f file  ·  [ -d folder ]  ·  [ $a -lt 3 ]  ·  [ -z \"$x\" ]\n  Files, numbers and text, for if and while.",
        ["alias"] = "alias ll='ls -l'  ·  unalias ll  ·  alias\n  Short names for commands (this session).",
        ["cal"] = "cal [month] [year]\n  A calendar.",
        ["file"] = "file <file>\n  What kind of file it is, from its first bytes.",
        ["date"] = "date [-u] [-d when] [+%Y-%m-%d %H:%M:%S]\n  The date and time.",
        ["seq"] = "seq [-w] [-s sep] [first [step]] last\n  Numbers in a row.",
        ["sleep"] = "sleep <seconds|2m|1h>\n  Wait.",
        ["read"] = "read [-p prompt] [-s] [-t secs] [-r] name...\n  A line from a pipe or a file (< f), or typed in.",
        ["source"] = "source <script.sh> [args]  ·  ./script.sh  ·  sh script.sh\n  Run a script (scripts live in /data).",
        ["parallel"] = "parallel [-j N] command {} ::: a b c\n  Run several at once, merge as each finishes.",
        ["jobs"] = "cmd &  ·  jobs  ·  wait [%N]  ·  kill %N\n  Background jobs.",
        ["kill"] = "kill %N\n  Stop a background job of this shell (never a Windows program).",
        ["env"] = "env  ·  set  ·  export x=1  ·  unset x  ·  readonly x  ·  local x (in a function)\n  Variables.",
        ["time"] = "time <command>\n  How long it took.",
        ["clear"] = "clear\n  Clear the screen.",
        ["exit"] = "exit [code]  ·  return [code]  ·  break [N]  ·  continue [N]\n  End a script, a function or a loop.",
        ["where"] = "where\n  What this shell is, where you are, what you can read and write.",
        ["peek"] = "peek <pattern> <file>\n  Matches with line numbers and 2 lines around, the first 50.",
        ["redact"] = "redact [file]\n  The text with passwords, keys and tokens as **** (the file isn't changed).",
        ["hash"] = "hash <file>\n  The SHA-256 of a file.",
        ["whoami"] = "whoami  ·  hostname  ·  uname [-a]\n  Who and where.",
        ["true"] = "true  ·  false  ·  :\n  Exit 0, exit 1, nothing.",
        ["veraxfer"] = "veraxfer <command> ...\n  The same as typing the command: VeraXfer's own commands (help lists them), so pasted veraxfer lines work.",
        ["vxcli"] = "vxcli <command> ...\n  The old name of veraxfer: lines written for it still work here.",
    };

    // every command the shell knows (Tab, which, help)
    private static readonly string[] ShCmds = ShHelp.Keys
        .Concat(new[] { "ll", "dir", "egrep", "fgrep", "readlink", "type", "dirname", "md5sum", "sha1sum", "sha512sum", "gawk", "hexdump", "unalias", "[", "false", ":", ".", "sh", "bash",
            "wait", "export", "unset", "set", "printenv", "declare", "typeset", "readonly", "local", "return", "break", "continue", "quit", "logout", "cls", "less", "more", "until" })
        .Concat(VxCommands.Names)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>help / man text: everything (null), or one command.</summary>
    public static string Help(string? command)
    {
        if (!string.IsNullOrWhiteSpace(command))
        {
            string c = command.Trim();
            if (c is "resume" or "cancel") c = "pause";
            if (c == "send") c = "upload";
            if (VxCommands.Help.TryGetValue(c, out var vx)) return vx.Replace("veraxfer ", "", StringComparison.Ordinal) + "\n  (veraxfer " + c + " ... works too)";
            if (ShHelp.TryGetValue(c, out var sh)) return sh;
            var alias = c switch
            {
                "ll" or "dir" => "ls", "egrep" or "fgrep" => "grep", "dirname" => "basename", "readlink" => "realpath", "type" => "which", "md5sum" or "sha1sum" or "sha512sum" => "sha256sum",
                "gawk" => "awk", "hexdump" => "xxd", "unalias" => "alias", "[" => "test", "false" or ":" => "true", "." or "sh" or "bash" => "source", "wait" => "jobs", "export" or "unset" or "set" or "printenv" or "declare" or "typeset" or "readonly" or "local" => "env",
                "return" or "break" or "continue" or "quit" or "logout" => "exit", "cls" => "clear", "less" or "more" => "cat", "hostname" or "uname" => "whoami", _ => null,
            };
            if (alias != null) return Help(alias);
            if (ShKeywords.Contains(c)) return c + " is part of the language: if / then / elif / else / fi, for / while / until / do / done, case / in / esac, f() { ...; }";
            return "";
        }
        var sb = new StringBuilder();
        sb.Append("VeraXfer's Terminal: a Linux-like shell. Every command is VeraXfer's own; nothing here starts another program or goes on the network by itself.\n");
        sb.Append("Folders: /downloads and /data (read and write) · /transfers /servers /history (VeraXfer's, read only).\n\n");
        sb.Append("VERAXFER (the same as veraxfer; you typed it, so it runs with your rights, through VeraXfer and its rules)\n");
        foreach (var h in VxCommands.Help.Values) sb.Append("  ").Append(h.Replace("veraxfer ", "", StringComparison.Ordinal).Replace("\n", "\n  ", StringComparison.Ordinal)).Append('\n');
        sb.Append("\nFILES\n  ls cd pwd tree cat head tail grep sort uniq wc cp mv mkdir rm rmdir touch find stat du df realpath basename dirname hash where peek redact\n");
        sb.Append("TEXT\n  echo printf cut tr sed awk xargs rev nl shuf tac paste column fold comm diff split strings expr bc numfmt xxd od jq base64 sha256sum md5sum file cal date seq\n");
        sb.Append("SHELL\n  cmd | cmd · > f · >> f · < f · 2>/dev/null · &> f · <<EOF · <<< text · ; && || · cmd & (jobs wait kill) · $(cmd) $((1+2)) ${x:-d} {1..5} *.txt\n");
        sb.Append("  x=1 · a=(x y) · f() { local n=$1; } · if/then/elif/else/fi · for/while/until do done · case esac · [[ ]] test read source parallel watch alias time\n");
        sb.Append("\nhelp <command> for one. Tab completes. Ctrl+C stops.");
        return sb.ToString();
    }

    private int Man(string id, ShCtx c)
    {
        var t = Help(id);
        if (t.Length == 0) { Err(c, "man: no command called " + id + " (help lists them)"); return 1; }
        OL(c, t);
        return 0;
    }

    private void Help(ShCtx c) => OL(c, Help((string?)null));
}
