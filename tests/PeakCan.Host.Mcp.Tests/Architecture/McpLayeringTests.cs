using FluentAssertions;
using NetArchTest.Rules;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Architecture;

public sealed class McpLayeringTests
{
    [Fact]
    public void Mcp_DoesNotReferenceWpfOrInfrastructure()
    {
        var assembly = typeof(PeakCan.Host.Mcp.ToolCatalog).Assembly;
        var result = Types.InAssembly(assembly)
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
