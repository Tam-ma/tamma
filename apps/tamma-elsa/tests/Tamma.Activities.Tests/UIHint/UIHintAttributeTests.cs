using System.Reflection;
using Elsa.Workflows.Attributes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;

namespace Tamma.Activities.Tests.UIHint;

/// <summary>
/// Verifies that activity input properties have the expected UIHint attributes.
/// These attributes control which editor component ELSA Studio renders.
/// </summary>
[TestFixture]
public class UIHintAttributeTests
{
    [Test]
    public void WaitForPlanApprovalActivity_PlanJson_HasJsonEditorUIHint()
    {
        var property = typeof(WaitForPlanApprovalActivity).GetProperty("PlanJson");
        property.Should().NotBeNull("WaitForPlanApprovalActivity must have a PlanJson property");

        var inputAttr = property!.GetCustomAttribute<InputAttribute>();
        inputAttr.Should().NotBeNull("PlanJson must have an [Input] attribute");
        inputAttr!.UIHint.Should().Be("json-editor",
            "PlanJson should use the json-editor UI hint for JSON editing");
    }
}
