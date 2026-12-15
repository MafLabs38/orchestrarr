using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Host.Missions.Acts;

/// <summary>
/// The credential with which a free agent pushes its own branch (ADR 0048, ADR 0057): made by the control plane for this mission only, for its one repository and for an hour at most, after the conductor authorised the act with
/// the power read now; it may change the pipeline files only when the operation is about them and the approved frame leaves them open. The runner asks again before it expires: the stop, a withdrawn approval or an expired
/// mandate then refuse, and the agent can no longer push. The token goes to the runner and nowhere else: not to the audit trail, the progress or the logs.
/// </summary>
internal sealed class PushCredentialAct(ActSupport support, IPushCredentials? credentials = null, PushCredentialLedger? ledger = null)
{
    public async Task<IResult> IssueAsync(string id, string runner, CancellationToken ct)
    {
        if (support.Open(id, runner) is not { } target || target.Mission is not { World: World.Staging })
        {
            return Results.NotFound();
        }
        var repository = target.Repository;
        var authorisation = await support.Conductor.AuthoriseActAsync(id, GatedAct.PushBranch, null, ct, repository);
        if (!authorisation.Allowed)
        {
            // What was given before is taken back on the forge, not only on the machine
            if (ledger is not null)
            {
                _ = await ledger.RevokeAsync(id, $"the control plane refused to renew it ({ActSupport.Describe(authorisation)})", ct);
            }
            support.Say(id, $"no push credential: {ActSupport.Describe(authorisation)}");
            support.Changed(id);
            return Results.Ok(new PushCredentialResponse(false, authorisation.Refusal ?? ActSupport.Describe(authorisation), null, null, []));
        }
        var grant = PushGrants.For(target.Entry, target.Mission.Frame);
        if (credentials is null || await credentials.IssueAsync(repository, grant.Pipelines, ct) is not { } issued)
        {
            return Results.Ok(new PushCredentialResponse(false, "no push credential can be made now (Missions:SandboxAgentTokenFile or SandboxAgentApp, the repositories of Missions:SandboxMergeRepositories, or the forge did not answer)", null, null, [], Retry: credentials is not null));
        }
        var until = issued.Revocable ? $"until {issued.ExpiresAt:u}" : "the operator's own key, which Orchestrarr cannot take back";
        var said = $"push credential for {repository} ({string.Join(", ", issued.Permissions)}) {until}: {grant.Justification}";
        // Kept before anything else can fail, so that whatever happens next it is revoked on the forge (and tried again if the forge does not confirm)
        if (issued.Revocable)
        {
            ledger?.Issued(id, issued.Token, issued.ExpiresAt);
        }
        if (!await support.RecordAsync(id, GatedAct.PushBranch, said, ct))
        {
            // A credential whose making cannot be written down is not handed out, and is revoked at once
            _ = ledger is null ? await credentials.RevokeAsync(issued.Token, ct) : await ledger.RevokeAsync(id, "the audit trail cannot be written", ct) > 0;
            return Results.Ok(new PushCredentialResponse(false, "the audit trail cannot be written: no power is granted", null, null, []));
        }
        support.Say(id, said);
        support.Changed(id);
        return Results.Ok(new PushCredentialResponse(true, null, issued.Token, issued.ExpiresAt, issued.Permissions));
    }

    /// <summary>The runner placed a renewed credential (<paramref name="keepLatest"/>): the earlier ones are revoked; or the agent is done: every one made for it is revoked on the forge at once (the driver's pass revokes them too once the mission no longer runs).</summary>
    public async Task<IResult> ReleaseAsync(string id, string runner, bool? keepLatest, CancellationToken ct)
    {
        if (!support.Owns(id, runner))
        {
            return Results.NotFound();
        }
        if (ledger is null)
        {
            return Results.Ok(new { revoked = 0 });
        }
        var revoked = keepLatest == true ? await ledger.RevokeEarlierAsync(id, ct) : await ledger.RevokeAsync(id, "the agent is done", ct);
        return Results.Ok(new { revoked });
    }
}
