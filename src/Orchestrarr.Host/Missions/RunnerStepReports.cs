using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Metrics;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Live;

namespace Orchestrarr.Host.Missions;

/// <summary>
/// What a runner says of the steps inside its world as they begin and end (ADR 0100). Only the runner that owns a mission that is at work is heard, only the steps of the list are taken, and the time is the control plane's own:
/// a runner's clock cannot bend a measure.
/// </summary>
internal sealed class RunnerStepReports(IMissionStore missions, IMandateLedger mandates, IProblemStore problems, IStepSpanStore steps, TimeProvider time, ILiveNotifier live)
{
    public IResult Accept(string id, string runner, MissionStepRequest request)
    {
        if (!MissionRunnerEndpoints.Owns(id, runner, missions, mandates) || missions.Get(id) is not { State: MissionState.Mandated or MissionState.Running } mission)
        {
            return Results.NotFound();
        }
        if (request.Step is not { } step || !StepNames.IsRunnerStep(step) || request.State is not ("begin" or "end"))
        {
            return Results.BadRequest(new { error = "the step is one of the steps that a runner reports, and its state is begin or end" });
        }
        var now = time.GetUtcNow();
        if (request.State == "begin")
        {
            var run = problems.Get(mission.ProblemId);
            steps.Begin(new StepSpan(mission.ProblemId, mission.Id, mission.World.ToString(), StepSpan.KindOf(run), StepSpan.RepositoryOf(run), step, now, null, StepOutcomes.Running));
        }
        else
        {
            _ = steps.End(mission.Id, step, now, request.Outcome == StepOutcomes.Failed ? StepOutcomes.Failed : StepOutcomes.Done);
        }
        live.Publish(LiveTopics.Metrics, mission.Id);
        return Results.Ok();
    }
}
