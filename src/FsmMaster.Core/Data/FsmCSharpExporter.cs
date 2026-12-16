// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace FsmMaster;

// Renders an FsmEditSet as a C# object-initializer snippet - the File ▸ "Copy Edits As C#" entry point
// (see FsmRightPanel.CopyActiveEditsAsCSharp), for pasting a reproduction into a bug report or baking a
// preset straight into a loader's own source rather than shipping it as a JSON save file. Emits the same
// FsmEditModels types FsmEditManager.ApplyEditSet already consumes, so the output can be handed straight
// to that call once pasted somewhere with access to FsmMaster.Core's internals.
internal static class FsmCSharpExporter
{
    // pinnedSceneName overrides the set's own SceneName, matching FsmSaveDataStore.ToJson - the Export
    // dialog's Global switch means the same thing for every way a set leaves the mod. A blank one is left
    // out of the initializer entirely rather than emitted as "", since that is the field's own default.
    public static string ToCSharp(FsmEditSet edits, string? pinnedSceneName = null)
    {
        var sb = new StringBuilder();
        string sceneName = pinnedSceneName ?? edits.SceneName;
        sb.Append("var editSet = new FsmEditSet { FsmKey = ").Append(Literal(edits.FsmKey));
        if (sceneName.Length > 0)
        {
            sb.Append(", SceneName = ").Append(Literal(sceneName));
        }

        sb.Append(" };\n");

        foreach (VariableAddition v in edits.VariableAdditions)
        {
            sb.Append("editSet.VariableAdditions.Add(new VariableAddition { VariableType = ").Append(Literal(v.VariableType))
              .Append(", Name = ").Append(Literal(v.Name)).Append(" });\n");
        }

        foreach (VariableOverride v in edits.VariableOverrides)
        {
            sb.Append("editSet.VariableOverrides.Add(new VariableOverride { VariableType = ").Append(Literal(v.VariableType))
              .Append(", Name = ").Append(Literal(v.Name))
              .Append(", ArrayIndex = ").Append(Literal(v.ArrayIndex))
              .Append(", StringValue = ").Append(Literal(v.StringValue)).Append(" });\n");
        }

        foreach (ActionFieldOverride v in edits.ActionFieldOverrides)
        {
            sb.Append("editSet.ActionFieldOverrides.Add(new ActionFieldOverride { StateName = ").Append(Literal(v.StateName))
              .Append(", ActionIndex = ").Append(Literal(v.ActionIndex))
              .Append(", ExpectedActionTypeName = ").Append(Literal(v.ExpectedActionTypeName))
              .Append(", FieldName = ").Append(Literal(v.FieldName))
              .Append(", ArrayIndex = ").Append(Literal(v.ArrayIndex))
              .Append(", StringValue = ").Append(Literal(v.StringValue)).Append(" });\n");
        }

        foreach (ActionFieldBinding v in edits.ActionFieldBindings)
        {
            sb.Append("editSet.ActionFieldBindings.Add(new ActionFieldBinding { StateName = ").Append(Literal(v.StateName))
              .Append(", ActionIndex = ").Append(Literal(v.ActionIndex))
              .Append(", ExpectedActionTypeName = ").Append(Literal(v.ExpectedActionTypeName))
              .Append(", FieldName = ").Append(Literal(v.FieldName))
              .Append(", ArrayIndex = ").Append(Literal(v.ArrayIndex))
              .Append(", VariableName = ").Append(Literal(v.VariableName))
              .Append(", LiteralValue = ").Append(Literal(v.LiteralValue)).Append(" });\n");
        }

        foreach (ActionEnabledOverride v in edits.ActionEnabledOverrides)
        {
            sb.Append("editSet.ActionEnabledOverrides.Add(new ActionEnabledOverride { StateName = ").Append(Literal(v.StateName))
              .Append(", ActionIndex = ").Append(Literal(v.ActionIndex))
              .Append(", ExpectedActionTypeName = ").Append(Literal(v.ExpectedActionTypeName))
              .Append(", Enabled = ").Append(Literal(v.Enabled)).Append(" });\n");
        }

        foreach (ActionReorder v in edits.ActionReorders)
        {
            sb.Append("editSet.ActionReorders.Add(new ActionReorder { StateName = ").Append(Literal(v.StateName))
              .Append(", OriginalIndices = new List<int> { ").Append(JoinInts(v.OriginalIndices)).Append(" } });\n");
        }

        foreach (ActionStructureOp v in edits.ActionStructureOps)
        {
            sb.Append("editSet.ActionStructureOps.Add(new ActionStructureOp { StateName = ").Append(Literal(v.StateName))
              .Append(", IsInsert = ").Append(Literal(v.IsInsert))
              .Append(", Index = ").Append(Literal(v.Index))
              .Append(", ActionTypeName = ").Append(Literal(v.ActionTypeName))
              .Append(", ExpectedActionTypeName = ").Append(Literal(v.ExpectedActionTypeName)).Append(" });\n");
        }

        foreach (string stateName in edits.DisabledStates)
        {
            sb.Append("editSet.DisabledStates.Add(").Append(Literal(stateName)).Append(");\n");
        }

        foreach (StateAddition v in edits.StateAdditions)
        {
            sb.Append("editSet.StateAdditions.Add(new StateAddition { StateName = ").Append(Literal(v.StateName))
              .Append(", X = ").Append(Literal(v.X))
              .Append(", Y = ").Append(Literal(v.Y)).Append(" });\n");
        }

        foreach (StatePositionOverride v in edits.StatePositions)
        {
            sb.Append("editSet.StatePositions.Add(new StatePositionOverride { StateName = ").Append(Literal(v.StateName))
              .Append(", X = ").Append(Literal(v.X))
              .Append(", Y = ").Append(Literal(v.Y)).Append(" });\n");
        }

        foreach (StateColorOverride v in edits.StateColors)
        {
            sb.Append("editSet.StateColors.Add(new StateColorOverride { StateName = ").Append(Literal(v.StateName))
              .Append(", ColorIndex = ").Append(Literal(v.ColorIndex)).Append(" });\n");
        }

        foreach (TransitionRetarget v in edits.TransitionRetargets)
        {
            sb.Append("editSet.TransitionRetargets.Add(new TransitionRetarget { StateName = ").Append(Literal(v.StateName))
              .Append(", EventName = ").Append(Literal(v.EventName))
              .Append(", NewStateName = ").Append(Literal(v.NewStateName))
              .Append(", NewToState = ").Append(Literal(v.NewToState))
              .Append(", NewEventName = ").Append(Literal(v.NewEventName)).Append(" });\n");
        }

        foreach (StateTransitionAddition v in edits.StateTransitionAdditions)
        {
            sb.Append("editSet.StateTransitionAdditions.Add(new StateTransitionAddition { StateName = ").Append(Literal(v.StateName))
              .Append(", EventName = ").Append(Literal(v.EventName))
              .Append(", ToState = ").Append(Literal(v.ToState)).Append(" });\n");
        }

        foreach (EventAddition v in edits.EventAdditions)
        {
            sb.Append("editSet.EventAdditions.Add(new EventAddition { EventName = ").Append(Literal(v.EventName)).Append(" });\n");
        }

        foreach (GlobalEventAddition v in edits.GlobalEventAdditions)
        {
            sb.Append("editSet.GlobalEventAdditions.Add(new GlobalEventAddition { EventName = ").Append(Literal(v.EventName))
              .Append(", ToState = ").Append(Literal(v.ToState)).Append(" });\n");
        }

        foreach (SequencerOverride v in edits.SequencerOverrides)
        {
            sb.Append("editSet.SequencerOverrides.Add(new SequencerOverride { StateName = ").Append(Literal(v.StateName))
              .Append(", ActionIndex = ").Append(Literal(v.ActionIndex))
              .Append(", RepeatCount = ").Append(Literal(v.RepeatCount))
              .Append(", Pattern = new List<string> { ").Append(JoinStrings(v.Pattern)).Append(" } });\n");
        }

        return sb.ToString();
    }

    private static string JoinInts(List<int> values)
    {
        var parts = new string[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            parts[i] = values[i].ToString(CultureInfo.InvariantCulture);
        }

        return string.Join(", ", parts);
    }

    private static string JoinStrings(List<string> values)
    {
        var parts = new string[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            parts[i] = Literal(values[i]);
        }

        return string.Join(", ", parts);
    }

    private static string Literal(int value) => value.ToString(CultureInfo.InvariantCulture);

    // "R" for the same reason FsmSaveDataStore's wire form uses it (a hand-dragged node position is rarely
    // a round number), plus the "f" suffix the emitted field needs to compile as a float rather than a
    // double.
    private static string Literal(float value) => value.ToString("R", CultureInfo.InvariantCulture) + "f";

    private static string Literal(bool value) => value ? "true" : "false";

    // Manual C# string-literal escaping - no Roslyn/SymbolDisplay reference available to lean on here.
    // Covers the characters an FSM name/value string has actually been seen to contain: backslashes and
    // quotes from copy-pasted text, plus the three C0 control characters JsonUtility's own StringValue
    // round-trip already has to tolerate.
    private static string Literal(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
