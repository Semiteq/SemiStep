using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Configuration.Dto;
using SemiStep.Core.Configuration.Validation;

using Xunit;

namespace SemiStep.Tests.Core.Unit.Configuration.Validation;

/// <summary>
/// Pins each <see cref="CrossReferenceValidator"/> graph rule in isolation: a full config load also runs
/// the resolver, which rejects dangling targets and cycles on its own and would hide a removed rule.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Config")]
[Trait("Area", "NestedActions")]
public sealed class CrossReferenceValidatorGraphTests
{
	[Fact]
	public void DanglingTarget_Fails_WithSpecificMessage()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", 1, 9999))
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("targets undefined action id 9999", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void TargetIsAction_Fails_WithSpecificMessage()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", 1, 400)),
			Action(400, "OtherRoot")
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("which is role 'action'", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("must point at a 'subaction'", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void TargetIsAction_DeeperThanDepth1_StillFails()
	{
		// A subaction's OWN selector targets a role:action (a mis-tagged fragment deeper than
		// depth-1). The rule iterates every action's columns, so it must fire at any depth.
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", 1, 3002)),
			Subaction(3002, "Branch", Selector("deeper", 1, 400)),
			Action(400, "AnotherRoot")
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("targets action id 400", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("must point at a 'subaction'", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void OrphanSubaction_Fails_WithSpecificMessage()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root"),
			Subaction(3001, "Unreferenced", new ActionColumnDto { Key = "x", PropertyTypeId = "percent" })
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("orphan subaction", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("3001", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Cycle_Fails_WithSpecificMessage()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("enter", 1, 3002)),
			Subaction(3002, "A", Selector("link", 1, 3003)),
			Subaction(3003, "B", Selector("back", 1, 3002))
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("Cycle detected", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void SameSelectorTwoValuesToSameSubaction_Fails_WithSpecificMessage()
	{
		// One selector maps two values to the same subaction: its columns are reachable within the
		// root via two different activation paths. OR-activation is unsupported, so this fails.
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", new Dictionary<int, int> { [2] = 3002, [3] = 3002 })),
			Subaction(3002, "Shared", new ActionColumnDto { Key = "x", PropertyTypeId = "percent" })
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("more than one selector condition", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("'x'", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void DuplicateTargetId_ReportsSingleErrorPerDuplicateNamingChildKeys()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", new Dictionary<int, int> { [2] = 3002, [3] = 3002 })),
			Subaction(
				3002,
				"Shared",
				new ActionColumnDto { Key = "x", PropertyTypeId = "percent" },
				new ActionColumnDto { Key = "y", PropertyTypeId = "percent" })
		};

		var result = Validate(actions);

		var duplicateErrors = result.Errors
			.Where(error => error.Message.Contains("more than one selector condition", StringComparison.OrdinalIgnoreCase))
			.ToList();
		duplicateErrors.Should().ContainSingle();
		duplicateErrors[0].Message.Should().Contain("'x'");
		duplicateErrors[0].Message.Should().Contain("'y'");
	}

	[Fact]
	public void OutOfGroupTargetSelectorValue_Fails_WithColumnAndValue()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", 5, 3002)),
			Subaction(3002, "Manual", new ActionColumnDto { Key = "x", PropertyTypeId = "percent" })
		};

		var result = Validate(actions);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("'sel'", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains('5')
			&& e.Message.Contains("match_mode", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void SharedSubactionAcrossDistinctRoots_Passes()
	{
		// Cross-root sharing is allowed: each root resolves the shared subaction with its own path.
		var actions = new List<ActionDto>
		{
			Action(300, "RootOne", Selector("sel_one", 2, 3002)),
			Action(301, "RootTwo", Selector("sel_two", 3, 3002)),
			Subaction(3002, "Shared", new ActionColumnDto { Key = "x", PropertyTypeId = "percent" })
		};

		var result = Validate(actions);

		result.IsSuccess.Should().BeTrue();
	}

	[Fact]
	public void ValidNestedGraph_Passes()
	{
		var actions = new List<ActionDto>
		{
			Action(300, "Root", Selector("sel", 1, 3002)),
			Subaction(3002, "Manual", new ActionColumnDto { Key = "x", PropertyTypeId = "percent" })
		};

		var result = Validate(actions);

		result.IsSuccess.Should().BeTrue();
	}

	private static Result Validate(List<ActionDto> actions)
	{
		// Supply the supporting properties/columns/groups every referenced key needs so that only
		// the reference-graph rules under test can fail; the column/property/group existence rules
		// (validated by sibling methods) stay green.
		var properties = new List<PropertyDto>
		{
			new() { PropertyTypeId = "enum" },
			new() { PropertyTypeId = "percent" },
			new() { PropertyTypeId = "time" },
			new() { PropertyTypeId = "string" }
		};

		var columnKeys = actions
			.Where(action => action.Columns != null)
			.SelectMany(action => action.Columns!)
			.Select(column => column.Key!)
			.Distinct()
			.ToList();

		var columns = columnKeys
			.Select(key => new ColumnDto { Key = key })
			.ToList();

		var groups = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase)
		{
			["match_mode"] = new() { [0] = "Auto", [1] = "Manual", [2] = "BranchTwo", [3] = "BranchThree" }
		};

		return CrossReferenceValidator.Validate(properties, columns, groups, actions);
	}

	private static ActionDto Action(int id, string uiName, params ActionColumnDto[] columns)
	{
		return new ActionDto
		{
			Id = id,
			UiName = uiName,
			Role = "action",
			Columns = [.. columns]
		};
	}

	private static ActionDto Subaction(int id, string uiName, params ActionColumnDto[] columns)
	{
		return new ActionDto
		{
			Id = id,
			UiName = uiName,
			Role = "subaction",
			Columns = [.. columns]
		};
	}

	private static ActionColumnDto Selector(string key, int selectorValue, int targetId)
	{
		return Selector(key, new Dictionary<int, int> { [selectorValue] = targetId });
	}

	private static ActionColumnDto Selector(string key, Dictionary<int, int> targets)
	{
		return new ActionColumnDto
		{
			Key = key,
			PropertyTypeId = "enum",
			GroupName = "match_mode",
			Targets = targets
		};
	}
}
