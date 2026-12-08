using System.Reflection;
using FluentAssertions;
using NetArchTest.Rules;
using Xunit;

namespace PeakCan.Host.Analysis.Tests.Architecture;

public sealed class AnalysisLayeringTests
{
    private static readonly Assembly Analysis = typeof(PeakCan.Host.Analysis.Session.ISessionSources).Assembly;

    [Fact]
    public void Analysis_DoesNotReferenceWpfOrInfrastructure()
    {
        var result = Types.InAssembly(Analysis)
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Windows",
                "PresentationFramework",
                "WindowsBase",
                "PeakCan.Host.Infrastructure")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            string.Join(", ", result.FailingTypeNames ?? []));
    }
}
