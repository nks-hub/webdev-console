using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// Runs one deploy group: every host gets the same pipeline as a single deploy, and when any
/// of them fails the hosts that already switched go back to their previous release.
/// </summary>
internal sealed class DeployGroupRunner(
    IDeployGroupsRepository groups,
    IDeployRunsRepository runs,
    IDeployEventBroadcaster events,
    LocalDeployBackend backend,
    ILogger<DeployGroupRunner> logger)
{
    internal sealed record Member(
        string DeployId, string Host, string Source, string Target, LocalDeployBackend.Options Options,
        string? Branch = null, string? Commit = null);

    /// <returns>The final phase of the group.</returns>
    public async Task<string> RunAsync(
        string groupId, string domain, string releaseId, IReadOnlyList<Member> members, bool concurrent)
    {
        string phase;
        string? error;
        try
        {
            var outcomes = concurrent
                ? await Task.WhenAll(members.Select(m => DeployAsync(m, releaseId)))
                : await DeployInOrderAsync(members, releaseId);
            (phase, error) = await SettleAsync(groupId, members, outcomes);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Deploy group {GroupId} ended with an unexpected error", groupId);
            (phase, error) = ("group_failed", ex.Message);
        }

        await groups.UpdatePhaseAsync(groupId, phase, isTerminal: true, errorMessage: error, default);
        await events.BroadcastAsync("deploy:group-complete",
            new { groupId, domain, success = phase == "all_succeeded", phase, error });
        return phase;
    }

    private Task<LocalDeployBackend.Outcome> DeployAsync(Member m, string releaseId) =>
        backend.RunAsync(m.DeployId, releaseId, m.Source, m.Target, m.Options);

    /// <summary>One host after another; the hosts after a failed one are not touched.</summary>
    private async Task<LocalDeployBackend.Outcome[]> DeployInOrderAsync(IReadOnlyList<Member> members, string releaseId)
    {
        var outcomes = new List<LocalDeployBackend.Outcome>(members.Count);
        string? failedHost = null;
        foreach (var m in members)
        {
            if (failedHost is not null)
            {
                var reason = $"skipped because {failedHost} failed";
                await runs.MarkCompletedAsync(m.DeployId, success: false, exitCode: -2, errorMessage: reason, durationMs: 0, default);
                await runs.UpdateStatusAsync(m.DeployId, "cancelled", default);
                outcomes.Add(new LocalDeployBackend.Outcome("cancelled", reason, null));
                continue;
            }
            var outcome = await DeployAsync(m, releaseId);
            if (!outcome.Succeeded) failedHost = m.Host;
            outcomes.Add(outcome);
        }
        return [.. outcomes];
    }

    private async Task<(string Phase, string? Error)> SettleAsync(
        string groupId, IReadOnlyList<Member> members, IReadOnlyList<LocalDeployBackend.Outcome> outcomes)
    {
        var results = members.Zip(outcomes).ToList();
        var failed = results.Where(r => !r.Second.Succeeded).ToList();
        if (failed.Count == 0) return ("all_succeeded", null);

        var errors = failed.Select(r => $"{r.First.Host}: {r.Second.Error}").ToList();
        var succeeded = results.Where(r => r.Second.Succeeded).ToList();
        if (succeeded.Count == 0) return ("group_failed", string.Join("\n", errors));

        await groups.UpdatePhaseAsync(groupId, "rolling_back_all", isTerminal: false, errorMessage: null, default);
        var allBack = true;
        foreach (var (member, outcome) in succeeded)
        {
            var result = outcome.PreviousRelease is null
                ? new LocalDeployBackend.RollbackResult(null, "There is no previous release to roll back to.")
                : await backend.RollbackAsync(member.DeployId, member.Target, outcome.PreviousRelease,
                    expectedLive: null, member.Options, default);
            if (result.SwitchedTo is not null)
            {
                await runs.UpdateStatusAsync(member.DeployId, "rolled_back", default);
                continue;
            }
            allBack = false;
            errors.Add($"{member.Host}: stays on the new release. {result.Error}");
        }
        return (allBack ? "rolled_back" : "partial_failure", string.Join("\n", errors));
    }
}
