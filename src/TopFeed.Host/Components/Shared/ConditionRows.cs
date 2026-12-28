using TopFeed.Core.Classification;
using TopFeed.Core.Model;

namespace TopFeed.Host.Components.Shared;

/// <summary>A condition while it is edited.</summary>
public sealed class ConditionRow
{
    public string Field { get; set; } = FieldKeys.ChassisType;
    public ConditionOperator Operator { get; set; } = ConditionOperator.Is;
    public string Value { get; set; } = "";
    public RuleCondition ToCondition() => new() { Field = Field, Operator = Operator, Value = TemplateRuleEngine.NeedsValue(Operator) ? Value.Trim() : "" };
}

/// <summary>A group of conditions while it is edited, see <see cref="ConditionGroup"/>.</summary>
public class ConditionGroupRow
{
    public ConditionMode Mode { get; set; } = ConditionMode.All;
    public List<ConditionRow> Conditions { get; set; } = [];
    public List<ConditionGroupRow> Groups { get; set; } = [];

    public void Load(ConditionGroup g)
    {
        Mode = g.Mode;
        Conditions = g.Conditions.Select(c => new ConditionRow { Field = c.Field, Operator = c.Operator, Value = c.Value }).ToList();
        Groups = g.Groups.Select(s => { var row = new ConditionGroupRow(); row.Load(s); return row; }).ToList();
    }

    public ConditionGroup ToGroup() => new()
    {
        Mode = Mode, Conditions = Conditions.Select(c => c.ToCondition()).ToList(), Groups = Groups.Select(g => g.ToGroup()).ToList(),
    };
}
