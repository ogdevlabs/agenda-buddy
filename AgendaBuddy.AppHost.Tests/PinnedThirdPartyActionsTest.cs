using System.Text.RegularExpressions;
using Xunit;

namespace AgendaBuddy.AppHost.Tests;

/// <summary>
/// [security] (see docs/pdlc/design/container-and-cd-hardening/threat-model.md) — unpinned
/// third-party GitHub Actions allow a supply-chain substitution attack if a mutable tag/branch is
/// later re-pointed to malicious code. Structural, file-content-based; no live CI run needed.
/// </summary>
public class PinnedThirdPartyActionsTest
{
    private static readonly string[] ActionsRequiringPin = ["gitleaks-action", "trivy-action"];

    private static string RepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);

        while (current is not null && !File.Exists(Path.Combine(current.FullName, "agenda-buddy.sln")))
        {
            current = current.Parent;
        }

        if (current is null)
        {
            throw new InvalidOperationException(
                $"Could not locate repo root (agenda-buddy.sln) walking up from {AppContext.BaseDirectory}.");
        }

        return current.FullName;
    }

    [Fact]
    public void T001_GitleaksAndTrivyActionsArePinnedToFullCommitShas()
    {
        var workflowPath = Path.Combine(RepoRoot(), ".github", "workflows", "dotnet.yml");
        var lines = File.ReadAllLines(workflowPath);

        var usesLines = lines
            .Select((line, index) => (line: line.Trim(), lineNumber: index + 1))
            .Where(entry => entry.line.StartsWith("uses:", StringComparison.OrdinalIgnoreCase)
                         && ActionsRequiringPin.Any(action => entry.line.Contains(action, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.NotEmpty(usesLines); // the guard must actually find something to guard.

        var unpinned = new List<string>();

        foreach (var (line, lineNumber) in usesLines)
        {
            var match = Regex.Match(line, @"@([^\s#]+)");

            if (!match.Success || !Regex.IsMatch(match.Groups[1].Value, "^[0-9a-f]{40}$"))
            {
                unpinned.Add($"dotnet.yml:{lineNumber}: '{line}' does not reference a 40-character hex commit SHA.");
            }
        }

        Assert.True(unpinned.Count == 0, "Unpinned third-party Action(s):\n" + string.Join('\n', unpinned));
    }

    /// <summary>
    /// Every action not published by GitHub itself (<c>actions/*</c>) and not a local <c>./</c> workflow is pinned
    /// to a commit. Several run in jobs holding <c>id-token: write</c>, so a re-pointed tag would be handed a token
    /// that can sign in to Azure.
    /// </summary>
    [Fact]
    public void EveryThirdPartyActionInEveryWorkflowIsPinnedToACommitSha()
    {
        var workflows = Directory.GetFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.yml");
        var unpinned = new List<string>();
        var checkedCount = 0;

        foreach (var path in workflows)
        {
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                var match = Regex.Match(lines[index], @"^\s*(-\s+)?uses:\s*(?<target>[^\s#]+)");
                if (!match.Success) continue;

                var target = match.Groups["target"].Value.Trim('"', '\'');
                if (target.StartsWith("./", StringComparison.Ordinal)
                    || target.StartsWith("actions/", StringComparison.Ordinal))
                {
                    continue;
                }

                checkedCount++;
                var at = target.LastIndexOf('@');
                if (at < 0 || !Regex.IsMatch(target[(at + 1)..], "^[0-9a-f]{40}$"))
                {
                    unpinned.Add($"{Path.GetFileName(path)}:{index + 1}: '{target}'");
                }
            }
        }

        Assert.True(checkedCount > 0, "Found no third-party actions; the guard is not reading the workflows.");
        Assert.True(
            unpinned.Count == 0,
            "Third-party action(s) not pinned to a 40-character commit SHA:\n" + string.Join('\n', unpinned));
    }
}
