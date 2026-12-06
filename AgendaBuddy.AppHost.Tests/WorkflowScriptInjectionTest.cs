using System.Text.RegularExpressions;
using Xunit;

namespace AgendaBuddy.AppHost.Tests;

/// <summary>
/// A <c>${{ }}</c> expression inside a <c>run:</c> script is substituted into the script's source before the
/// shell parses it, so a value somebody else can write — a dispatch input, a PR title, a branch name, a commit
/// message — becomes shell code. Such values must reach a script through <c>env:</c> and be read as
/// <c>"$VAR"</c>.
/// </summary>
public class WorkflowScriptInjectionTest
{
    // Only fields that GitHub generates: commit SHAs and numbers cannot carry shell syntax.
    private static readonly Regex AllowedEventField = new(
        @"^github\.event\.(before|after|number|pull_request\.number|pull_request\.(base|head)\.sha)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Expression = new(@"\$\{\{(?<body>.*?)\}\}", RegexOptions.CultureInvariant);

    private static readonly Regex Reference = new(
        @"\b(?<ref>inputs\.[\w.-]+|github\.head_ref|github\.event\.[\w.-]+|github\.event\[[^\]]*\][\w.\[\]'""-]*)",
        RegexOptions.CultureInvariant);

    private static string RepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "agenda-buddy.sln")))
        {
            current = current.Parent;
        }

        return current?.FullName
            ?? throw new InvalidOperationException("Could not locate repo root (agenda-buddy.sln).");
    }

    /// <summary>Every line of every <c>run:</c> block, with its 1-based line number.</summary>
    internal static IEnumerable<(int Line, string Text)> RunBlockLines(string[] lines)
    {
        for (var index = 0; index < lines.Length; index++)
        {
            var match = Regex.Match(lines[index], @"^(?<indent>\s*)(?<dash>-\s+)?run:\s*(?<rest>.*)$");
            if (!match.Success) continue;

            var rest = match.Groups["rest"].Value;
            if (!rest.StartsWith('|') && !rest.StartsWith('>'))
            {
                yield return (index + 1, rest);
                continue;
            }

            var keyIndent = match.Groups["indent"].Length + match.Groups["dash"].Length;
            for (var next = index + 1; next < lines.Length; next++)
            {
                var line = lines[next];
                if (line.Trim().Length == 0) continue;
                if (line.Length - line.TrimStart().Length <= keyIndent) break;
                yield return (next + 1, line);
                index = next;
            }
        }
    }

    internal static IEnumerable<string> Violations(string[] lines)
    {
        foreach (var (line, text) in RunBlockLines(lines))
        {
            foreach (Match expression in Expression.Matches(text))
            {
                foreach (Match reference in Reference.Matches(expression.Groups["body"].Value))
                {
                    var name = reference.Groups["ref"].Value;
                    if (AllowedEventField.IsMatch(name)) continue;
                    yield return $"{line}: {name}";
                }
            }
        }
    }

    public static TheoryData<string> Workflows()
    {
        var data = new TheoryData<string>();
        foreach (var path in Directory.GetFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.yml")
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(path));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void NoRunScriptInterpolatesAWritableValue(string workflow)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), ".github", "workflows", workflow));

        var violations = Violations(lines).ToList();

        Assert.True(
            violations.Count == 0,
            $"{workflow} interpolates a caller-writable value into a run: script; pass it through env: instead:\n"
            + string.Join('\n', violations));
    }

    [Fact]
    public void TheGuardSeesWhatItIsMeantToRefuse()
    {
        string[] workflow =
        [
            "jobs:",
            "  a:",
            "    env:",
            "      SAFE: ${{ inputs.note }}",
            "    steps:",
            "      - run: echo ${{ github.head_ref }}",
            "      - name: multi",
            "        run: |",
            "          echo \"${{ inputs.note }}\"",
            "          echo ${{ github.event.pull_request.title }}",
            "          echo ${{ github.event.pull_request.head.sha }} ${{ github.event.before }}",
            "          echo ${{ steps.x.outputs.y }} ${{ github.event_name }}",
            "      - name: after",
            "        if: ${{ inputs.go }}",
        ];

        Assert.Equal(
            ["6: github.head_ref", "9: inputs.note", "10: github.event.pull_request.title"],
            Violations(workflow));
    }
}
