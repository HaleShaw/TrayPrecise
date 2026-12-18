using System.Text.RegularExpressions;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Errors;
using TrayPrecise.Core.Models;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>
/// Rule matching. Refuses to act on ambiguous identities instead of guessing.
/// Supports AND/OR combinations of conditions over icon identity fields.
/// </summary>
public sealed class RuleService : IRuleService
{
    private readonly RuleProcessInfo _processInfo = new();

    public IReadOnlyList<TrayIconEntry> Match(
        IReadOnlyList<TrayIconEntry> icons, HideRule rule)
    {
        if (!rule.IsEnabled || rule.Conditions.Count == 0)
            return Array.Empty<TrayIconEntry>();

        // The shell's own icons are never candidates. A rule that targets
        // explorer.exe must not be able to hide the volume / network panel.
        var deferred = rule.Conditions.Where(c => c.Field is RuleField.CommandLine or RuleField.WindowTitle).ToArray();
        var immediate = rule.Conditions.Except(deferred).ToArray();
        var all = rule.MatchMode == RuleMatchMode.All;
        var matches = new List<TrayIconEntry>();
        var candidates = new List<TrayIconEntry>();
        foreach (var icon in icons.Where(i => !i.IsShellIcon))
        {
            var matched = all ? immediate.All(c => EvaluateCondition(icon, c))
                              : immediate.Any(c => EvaluateCondition(icon, c));
            // AND can fail early, OR can succeed early. Query WMI or window
            // titles only where those fields can still change the result.
            if (all && !matched) continue;
            if (!all && matched) matches.Add(icon);
            else if (deferred.Length > 0) candidates.Add(icon);
            else if (all) matches.Add(icon);
        }
        var resolved = _processInfo.Resolve(candidates,
            deferred.Any(c => c.Field == RuleField.CommandLine),
            deferred.Any(c => c.Field == RuleField.WindowTitle));
        for (int i = 0; i < resolved.Count; i++)
        {
            var icon = resolved[i];
            if (all ? deferred.All(c => EvaluateCondition(icon, c))
                    : deferred.Any(c => EvaluateCondition(icon, c)))
                matches.Add(candidates[i]);
        }

        // Identity conflict: same key but different pid/path -> refuse.
        var groups = matches.GroupBy(i => i.IdentityKey);
        if (groups.Any(g => g.Select(i => i.Pid).Distinct().Count() > 1 ||
            g.Select(i => i.ExecutablePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1))
            throw new IdentityConflictException(
                $"Rule '{rule.Id}' matched conflicting identities; refusing to hide.");

        return matches;
    }

    private static bool EvaluateCondition(TrayIconEntry icon, RuleCondition condition)
    {
        if (condition.Field == RuleField.WindowTitle)
        {
            // Keep compatibility with existing rules that used tray tips as titles.
            var titles = new[] { icon.WindowTitle, icon.Tooltip.Length > 0 ? icon.Tooltip : icon.ProcessName }
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
            return titles.Length > 0 && (condition.Operator is RuleOperator.NotContains or RuleOperator.NotEquals
                ? titles.All(t => Compare(t, condition)) : titles.Any(t => Compare(t, condition)));
        }
        var field = FieldValue(icon, condition.Field);
        return Compare(field, condition);
    }

    private static bool Compare(string? field, RuleCondition condition)
    {
        var expected = condition.Value?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(field) || expected.Length == 0) return false;
        if (condition.Field == RuleField.ExePath && condition.Operator != RuleOperator.Regex)
            expected = expected.Trim('"');
        if (condition.Field == RuleField.ProcessName &&
            condition.Operator is RuleOperator.Equals or RuleOperator.NotEquals or RuleOperator.Contains or RuleOperator.NotContains &&
            expected.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !field.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            field += ".exe";
        if (expected.Length == 0) return false;

        if (condition.Operator == RuleOperator.Regex)
        {
            try { return Regex.IsMatch(field, expected, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)); }
            catch (ArgumentException) { return false; }
            catch (RegexMatchTimeoutException) { return false; }
        }

        if (condition.Operator == RuleOperator.ContainsAny)
        {
            var tokens = expected.Split(new[] { ',', ';', '|', '，', '；' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim()).Where(t => t.Length > 0);
            return tokens.Any(t => field.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        return condition.Operator switch
        {
            RuleOperator.Equals =>
                string.Equals(field, expected, StringComparison.OrdinalIgnoreCase),
            RuleOperator.NotEquals =>
                !string.Equals(field, expected, StringComparison.OrdinalIgnoreCase),
            RuleOperator.Contains => field.Contains(expected, StringComparison.OrdinalIgnoreCase),
            RuleOperator.NotContains => !field.Contains(expected, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static string? FieldValue(TrayIconEntry icon, RuleField field) => field switch
    {
        RuleField.ExePath => icon.ExecutablePath,
        RuleField.CommandLine => icon.CommandLine,
        RuleField.InstanceFingerprint => icon.InstanceFingerprint,
        RuleField.ProcessName => icon.ProcessName,
        RuleField.UiPid => icon.Pid.ToString(),
        _ => null,
    };
}
