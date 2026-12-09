using System.Text;
using Xunit;

namespace ContinuousDisplay.UnitTests;

/// <summary>
/// 静态扫描 src/ImageManager.App 下的 Task.Run / Task.Factory.StartNew 后台线程代码块，
/// 防止再次出现未经 Dispatcher 派发就访问 Window.DataContext / _getVm() / _owner / 控件集合
/// 等导致 Avalonia Dispatcher.VerifyAccess() 崩溃的跨线程回归。
/// </summary>
public sealed class UiThreadSafetyBoundaryTests
{
    private static readonly string[] DispatcherReentryPrefixes =
    [
        "Dispatcher.UIThread.InvokeAsync(",
        "Dispatcher.UIThread.Invoke(",
        "Dispatcher.UIThread.Post(",
        "App.UI.InvokeAsync(",
        "App.UI.Post(",
        "_dispatcher.InvokeAsync(",
        "_dispatcher.Post(",
        "_ui.InvokeAsync(",
        "_ui.Post(",
        "_uiDispatcher.InvokeAsync(",
        "_uiDispatcher.Post("
    ];

    private static readonly (string Pattern, string Description)[] ForbiddenPatterns =
    [
        ("_getVm(", "调用 _getVm()（通常读取 Window.DataContext）"),
        ("_getVmOrNull(", "调用 _getVmOrNull()（通常读取 Window.DataContext）"),
        ("_requireVm(", "调用 _requireVm()（通常读取 Window.DataContext）"),
        ("_owner.", "直接访问 Window 实例 _owner"),
        ("_controls.", "直接访问 UI 控件集合 _controls"),
        (".DataContext", "直接访问 Avalonia StyledElement.DataContext"),
        ("TopLevel.GetTopLevel(", "在后台线程调用 TopLevel.GetTopLevel()"),
        ("GetAvailability(", "调用无 vm 参数的 GetAvailability()（内部经 _getVm() 读取 UI 线程属性）")
    ];

    [Fact]
    public void AppBackgroundTasks_DoNotAccessUiThreadBoundMembersDirectly()
    {
        var appDir = FindAppSourceDirectory();
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                continue;

            var relative = Path.GetRelativePath(appDir, file).Replace('\\', '/');
            var source = File.ReadAllText(file);
            foreach (var v in FindViolations(relative, source))
                violations.Add(v);
        }

        Assert.True(
            violations.Count == 0,
            "检测到后台线程直接访问 UI 线程对象/委托（请先在 UI 线程捕获快照，或通过 Dispatcher 派发）：" +
            Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Scanner_DetectsForbiddenUiAccessInsideTaskRun()
    {
        const string badSource = """
            class Sample {
                void M(string p, object c) {
                    _ = Task.Run(() => _getVm().StatusText);
                    _ = Task.Run(() => IsSourceAvailable(p));
                    _ = Task.Run(() => _owner.Title);
                    _ = Task.Run(() => c.DataContext);
                    _ = Task.Run(() => TopLevel.GetTopLevel(c));
                    _ = Task.Factory.StartNew(() => _requireVm());
                    _ = Task.Run(() => _controls.Owner);
                }
            }
            """;

        var findings = FindViolations("Sample.cs", badSource);
        Assert.Equal(7, findings.Count);
    }

    [Fact]
    public void Scanner_AllowsUiThreadCapturedSnapshotsDispatcherReentryCommentsAndStrings()
    {
        const string goodSource = """"
            class Sample {
                void M(object vm, string p) {
                    var snapshot = _getVm();
                    _ = Task.Run(async () => {
                        // _getVm() and _owner.Title inside comment must be ignored
                        /* c.DataContext in block comment */
                        var msg = "_getVm() _owner.Title .DataContext";
                        var verbatim = @"TopLevel.GetTopLevel(x) ""_requireVm()""";
                        var ok = IsSourceAvailable(vm, p);
                        await Dispatcher.UIThread.InvokeAsync(() => {
                            _owner.Title = _getVm().Title;
                            _ = _controls.Owner.DataContext;
                        });
                        _dispatcher.Post(() => _requireVm().Refresh());
                        return (msg, verbatim, ok);
                    });
                }
            }
            """";

        var findings = FindViolations("Sample.cs", goodSource);
        Assert.Empty(findings);
    }

    internal static List<string> FindViolations(string fileLabel, string source)
    {
        var masked = MaskCommentsAndStrings(source);
        var rawLines = source.Split('\n');
        var results = new List<string>();

        var idx = 0;
        while (idx < masked.Length)
        {
            var start = FindNextBackgroundCall(masked, idx, out var openParen);
            if (start < 0)
                break;

            var closeParen = FindMatchingParen(masked, openParen);
            if (closeParen < 0)
                break;

            ScanRegion(fileLabel, masked, rawLines, openParen + 1, closeParen, results);
            idx = closeParen + 1;
        }

        return results;
    }

    private static void ScanRegion(
        string fileLabel,
        string masked,
        string[] rawLines,
        int start,
        int end,
        List<string> results)
    {
        var i = start;
        while (i < end)
        {
            // Skip nested callbacks dispatched back onto the UI thread.
            if (TryMatchAnyPrefix(masked, i, end, DispatcherReentryPrefixes, out var reentryOpenParen))
            {
                var reentryClose = FindMatchingParen(masked, reentryOpenParen);
                if (reentryClose > reentryOpenParen && reentryClose <= end)
                {
                    i = reentryClose + 1;
                    continue;
                }
            }

            // Check 1-arg instance call IsSourceAvailable(path) (2-arg static IsSourceAvailable(vm, path) is safe).
            if (MatchesTokenAt(masked, i, end, "IsSourceAvailable(") &&
                !IsMemberAccessBefore(masked, i))
            {
                var open = i + "IsSourceAvailable".Length;
                var close = FindMatchingParen(masked, open);
                if (close > open && close <= end && !ContainsTopLevelComma(masked, open + 1, close))
                {
                    RecordIfNotAllowed(fileLabel, masked, rawLines, i,
                        "调用单参数 IsSourceAvailable(path)（内部经 _getVm() 读取 UI 线程属性）", results);
                }
                i = open + 1;
                continue;
            }

            var matched = false;
            foreach (var (pattern, description) in ForbiddenPatterns)
            {
                if (!MatchesTokenAt(masked, i, end, pattern))
                    continue;

                if (pattern == "GetAvailability(" && IsMemberAccessBefore(masked, i))
                    continue;

                RecordIfNotAllowed(fileLabel, masked, rawLines, i, description, results);
                i += pattern.Length;
                matched = true;
                break;
            }

            if (!matched)
                i++;
        }
    }

    private static void RecordIfNotAllowed(
        string fileLabel,
        string masked,
        string[] rawLines,
        int index,
        string description,
        List<string> results)
    {
        var line = CountLineNumber(masked, index);
        var rawLine = line - 1 < rawLines.Length ? rawLines[line - 1].Trim() : string.Empty;
        if (rawLine.Contains("ui-thread-safety: allow(", StringComparison.Ordinal))
            return;

        results.Add($"  {fileLabel}:{line} — {description}: {rawLine}");
    }

    private static int FindNextBackgroundCall(string masked, int from, out int openParen)
    {
        openParen = -1;
        string[] triggers = ["Task.Run(", "Task.Factory.StartNew("];
        var best = -1;
        var bestLen = 0;

        foreach (var trigger in triggers)
        {
            var pos = from;
            while (pos < masked.Length)
            {
                var found = masked.IndexOf(trigger, pos, StringComparison.Ordinal);
                if (found < 0)
                    break;
                if (IsBoundaryBefore(masked, found) && (best < 0 || found < best))
                {
                    best = found;
                    bestLen = trigger.Length;
                    break;
                }
                pos = found + 1;
            }
        }

        if (best >= 0)
            openParen = best + bestLen - 1;
        return best;
    }

    private static bool TryMatchAnyPrefix(string masked, int index, int end, string[] prefixes, out int openParen)
    {
        foreach (var prefix in prefixes)
        {
            if (MatchesTokenAt(masked, index, end, prefix))
            {
                openParen = index + prefix.Length - 1;
                return true;
            }
        }

        openParen = -1;
        return false;
    }

    private static bool MatchesTokenAt(string masked, int index, int end, string pattern)
    {
        if (index + pattern.Length > end)
            return false;
        if (!masked.AsSpan(index, pattern.Length).Equals(pattern.AsSpan(), StringComparison.Ordinal))
            return false;
        if (pattern[0] != '.' && !IsBoundaryBefore(masked, index))
            return false;
        return true;
    }

    private static bool IsBoundaryBefore(string text, int index)
    {
        if (index == 0)
            return true;
        var prev = text[index - 1];
        return !(char.IsLetterOrDigit(prev) || prev == '_');
    }

    private static bool IsMemberAccessBefore(string text, int index)
    {
        var j = index - 1;
        while (j >= 0 && char.IsWhiteSpace(text[j]))
            j--;
        return j >= 0 && text[j] == '.';
    }

    private static int FindMatchingParen(string masked, int openParen)
    {
        var depth = 0;
        for (var i = openParen; i < masked.Length; i++)
        {
            if (masked[i] == '(') depth++;
            else if (masked[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static bool ContainsTopLevelComma(string masked, int start, int end)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            switch (masked[i])
            {
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    return true;
            }
        }
        return false;
    }

    private static int CountLineNumber(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n')
                line++;
        }
        return line;
    }

    /// <summary>
    /// Replaces C# comments, char literals, and string literals (regular, verbatim, raw) with spaces
    /// while preserving exact newline positions for accurate line reporting.
    /// </summary>
    private static string MaskCommentsAndStrings(string source)
    {
        var sb = new StringBuilder(source.Length);
        var i = 0;
        var n = source.Length;

        while (i < n)
        {
            var c = source[i];
            var next = i + 1 < n ? source[i + 1] : '\0';

            // Line comment
            if (c == '/' && next == '/')
            {
                while (i < n && source[i] != '\n')
                {
                    sb.Append(source[i] == '\r' ? '\r' : ' ');
                    i++;
                }
                continue;
            }

            // Block comment
            if (c == '/' && next == '*')
            {
                sb.Append("  ");
                i += 2;
                while (i < n)
                {
                    if (source[i] == '*' && i + 1 < n && source[i + 1] == '/')
                    {
                        sb.Append("  ");
                        i += 2;
                        break;
                    }
                    sb.Append(source[i] is '\r' or '\n' ? source[i] : ' ');
                    i++;
                }
                continue;
            }

            // Raw string literal ("""...""")
            if (c == '"' && next == '"' && i + 2 < n && source[i + 2] == '"')
            {
                var quoteCount = 0;
                while (i < n && source[i] == '"') { sb.Append(' '); quoteCount++; i++; }
                while (i < n)
                {
                    if (source[i] == '"')
                    {
                        var run = 0;
                        while (i + run < n && source[i + run] == '"') run++;
                        for (var k = 0; k < run; k++) sb.Append(' ');
                        i += run;
                        if (run >= quoteCount)
                            break;
                        continue;
                    }
                    sb.Append(source[i] is '\r' or '\n' ? source[i] : ' ');
                    i++;
                }
                continue;
            }

            // Verbatim string literal (@"..." or $@"..." or @$"...")
            if ((c == '@' && next == '"') ||
                (c == '$' && next == '@' && i + 2 < n && source[i + 2] == '"') ||
                (c == '@' && next == '$' && i + 2 < n && source[i + 2] == '"'))
            {
                var prefixLen = c == '@' && next == '"' ? 2 : 3;
                for (var k = 0; k < prefixLen; k++) sb.Append(' ');
                i += prefixLen;
                while (i < n)
                {
                    if (source[i] == '"')
                    {
                        sb.Append(' ');
                        i++;
                        if (i < n && source[i] == '"') { sb.Append(' '); i++; continue; }
                        break;
                    }
                    sb.Append(source[i] is '\r' or '\n' ? source[i] : ' ');
                    i++;
                }
                continue;
            }

            // Regular string literal
            if (c == '"')
            {
                sb.Append(' ');
                i++;
                while (i < n)
                {
                    if (source[i] == '\\' && i + 1 < n)
                    {
                        sb.Append("  ");
                        i += 2;
                        continue;
                    }
                    var ch = source[i];
                    sb.Append(ch is '\r' or '\n' ? ch : ' ');
                    i++;
                    if (ch == '"')
                        break;
                }
                continue;
            }

            // Char literal
            if (c == '\'')
            {
                sb.Append(' ');
                i++;
                while (i < n)
                {
                    if (source[i] == '\\' && i + 1 < n)
                    {
                        sb.Append("  ");
                        i += 2;
                        continue;
                    }
                    var ch = source[i];
                    sb.Append(ch is '\r' or '\n' ? ch : ' ');
                    i++;
                    if (ch == '\'')
                        break;
                }
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string FindAppSourceDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ImageManager.App");
            if (Directory.Exists(candidate))
                return candidate;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/ImageManager.App from test output directory.");
    }
}
