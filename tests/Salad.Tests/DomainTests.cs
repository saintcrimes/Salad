using Salad.Core;
using Xunit;

namespace Salad.Tests;

public class DomainTests
{
    [Fact]
    public void DemoContainsParallelRootsAndJoin()
    {
        var plan = Plan.Demo("Build a feature");
        plan.Validate();
        Assert.Equal(2, plan.Tasks.Count(t => t.Dependencies.Length == 0));
        Assert.Equal(["design", "checks"], plan.Tasks[2].Dependencies);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("provider")]
    [InlineData("scope")]
    [InlineData("budget")]
    [InlineData("timeout")]
    [InlineData("criteria")]
    [InlineData("deliverable")]
    public void RejectsInvalidPlans(string problem)
    {
        var p = Plan.Demo("Test");
        var t = p.Tasks[0];
        p.Tasks[0] = problem switch
        {
            "cycle" => t with { Dependencies = ["summary"] },
            "missing" => t with { Dependencies = ["absent"] },
            "duplicate" => t with { Id = "checks" },
            "provider" => t with { Provider = "shell" },
            "scope" => t with { Scope = ["Demo/CHECKS.md"], Deliverables = ["Demo/CHECKS.md"] },
            "budget" => t with { ContextBytes = -1 },
            "timeout" => t with { TimeoutSeconds = 3601 },
            "criteria" => t with { Acceptance = [] },
            _ => t with { Deliverables = ["other.txt"] }
        };
        Assert.Throws<InvalidDataException>(() => p.Validate());
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows")]
    [InlineData("safe/.env")]
    [InlineData("config/production.env")]
    [InlineData("bin/tool")]
    [InlineData("secrets/config")]
    [InlineData("keys/test.pem")]
    [InlineData("CON.txt")]
    [InlineData("folder//file")]
    [InlineData(".git/hooks/post-checkout")]
    public void RejectsNonportableOrExcludedPaths(string path) => Assert.Throws<InvalidDataException>(() => Paths.Validate(path));

    [Fact]
    public void DependentCanEditSharedFile()
    {
        var p = Plan.Demo("Test");
        var t = p.Tasks[0];
        p.Tasks[2] = p.Tasks[2] with { Scope = t.Scope, Deliverables = t.Deliverables };
        p.Validate();
    }

    [Theory]
    [InlineData("Pending", "Ready", true)]
    [InlineData("Ready", "Running", true)]
    [InlineData("Running", "Interrupted", true)]
    [InlineData("Blocked", "Ready", true)]
    [InlineData("Pending", "Succeeded", false)]
    [InlineData("Succeeded", "Running", false)]
    [InlineData("Interrupted", "Running", false)]
    public void StatesAreExplicit(string from, string to, bool expected) =>
        Assert.Equal(expected, Transitions.Allows(from, to));
}
