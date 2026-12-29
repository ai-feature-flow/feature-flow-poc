using FeatureFlow.Interpreter.Wire;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>The plan as an agent sees it (<see cref="AgentPlans"/>).</summary>
public class AgentPlansTests
{
    [Fact]
    public void Only_a_running_step_with_planning_authority_sees_the_plan()
    {
        var part = new Part();
        var query = new AgentPlanQuery("run-1/plan/1", "self");
        Assert.Equal(AgentPlanView.Unavailable, part.AgentPlans.AgentPlan(query).Status);

        part.Running("plan");
        part.Running("read");

        var view = part.AgentPlans.AgentPlan(query);
        Assert.Equal(AgentPlanView.Ok, view.Status);
        Assert.Equal("running", view.Steps.Single(s => s.Id == "plan").Status);
        Assert.Equal(AgentPlanView.Unavailable, part.AgentPlans.AgentPlan(new AgentPlanQuery("run-1/read/1", "self")).Status);
    }
}
