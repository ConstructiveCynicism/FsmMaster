// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HutongGames.PlayMaker;

namespace FsmMaster;

// Discovers every concrete, constructible FsmStateAction subclass currently loaded into the process, for
// the Actions tab's "Add New Action" search box (FsmActionTypePicker) and AddAction's own construction of
// the chosen type. Scanned lazily, once, and cached - AppDomain.CurrentDomain.GetAssemblies() plus a
// per-assembly GetTypes() call is not something to repeat every keystroke.
internal static class FsmActionTypeCatalog
{
    // FullName is what ResolveActionType/TryCreateAction look up by, and what actually gets stored on
    // ActionStructureOp.ActionTypeName - DisplayName is only for the picker's UI, and is the short
    // Type.Name unless that collides with another loaded type sharing the same short name, in which case
    // it falls back to the fully-qualified name to keep every entry distinguishable.
    public readonly struct ActionTypeEntry
    {
        public readonly string DisplayName;
        public readonly string FullName;

        public ActionTypeEntry(string displayName, string fullName)
        {
            DisplayName = displayName;
            FullName = fullName;
        }
    }

    private static List<ActionTypeEntry>? _cache;
    private static Dictionary<string, Type>? _typesByFullName;

    public static List<ActionTypeEntry> GetAvailableActionTypes()
    {
        EnsureScanned();
        return _cache!;
    }

    public static FsmStateAction? TryCreateAction(string actionTypeFullName)
    {
        EnsureScanned();
        if (!_typesByFullName!.TryGetValue(actionTypeFullName, out Type? type))
        {
            return null;
        }

        if (Activator.CreateInstance(type) is not FsmStateAction action)
        {
            return null;
        }

        // PlayMaker's own editor calls this when a user adds a new action, to seed FsmInt/FsmString/
        // FsmEvent-typed fields with non-null defaults - confirmed neither PlayMakerFsmOps.AddAction/
        // InsertActionAfter nor anything in FsmState's own Init/Preprocess path calls it, so a freshly
        // constructed action left without this would NRE the moment its OnEnter/OnUpdate reads one of
        // those fields.
        action.Reset();

        // Many built-in actions' Reset() overrides explicitly null out their configurable fields (e.g.
        // HutongGames.PlayMaker.Actions.RandomEvent.Reset does `delay = null;`) rather than constructing
        // a fresh instance - confirmed against the decompiled Actions in
        // .claude/agent-context/silksong/Playmaker/decompiled-actions. In the real PlayMaker Editor those
        // nulls get patched up by an editor-only pass before the action is ever shown; loaded actions
        // reaching a live FSM through ActionData.LoadActions never hit this path at all, since the
        // serialized asset data already carries a concrete instance for every field. Neither path runs
        // for an action we construct directly via Activator, so without this, a freshly added action's
        // fields stay bare null references - rendering as an uneditable blank read-only row (see
        // FsmEditManager.TryFormatValue's null case) instead of a usable default value, and NREing inside
        // the action itself the first time the state runs it.
        PatchNullFields(action, type);
        return action;
    }

    // Fills in a default for every null reference-typed field an action's own Reset() left behind:
    // - NamedVariable subclasses (FsmInt/FsmString/FsmGameObject/...) and PlayMaker's other configurable
    //   wrapper classes (FsmOwnerDefault, FsmEventTarget, FsmProperty, ...), which are what the action's
    //   own code dereferences unconditionally;
    // - arrays, seeded empty rather than left null so an action iterating `field.Length` doesn't NRE and
    //   so the Actions tab's own array +/- rows have something to grow;
    // - plain strings, seeded empty for the same "editable rather than read-only blank" reason.
    // FsmEvent is deliberately left alone: it has no parameterless constructor (see the decompiled
    // FsmEvent - only FsmEvent(string) and FsmEvent(FsmEvent)), and null genuinely means "no event" for
    // every action that declares one, so the Activator call below just fails and falls through.
    private static void PatchNullFields(FsmStateAction action, Type type)
    {
        foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.DeclaringType == typeof(FsmStateAction) || field.FieldType.IsValueType)
            {
                continue;
            }

            if (field.GetValue(action) != null)
            {
                continue;
            }

            try
            {
                field.SetValue(action, CreateDefault(field.FieldType));
            }
            catch
            {
                // Any field type without a usable parameterless constructor (a UnityEngine.Object
                // reference, an interface, FsmEvent) stays null - that's the same thing PlayMaker's own
                // serialized action data carries for those, and leaving one null is far better than
                // throwing out of a rebuild the rest of the state's actions still depend on.
            }
        }
    }

    private static object? CreateDefault(Type fieldType)
    {
        if (fieldType == typeof(string))
        {
            return "";
        }

        if (fieldType.IsArray)
        {
            return Array.CreateInstance(fieldType.GetElementType()!, 0);
        }

        // Anything Unity owns (a Transform/GameObject/Material reference) must stay null - constructing
        // one would both fail and be meaningless as a "default value" for a configurable field.
        if (typeof(UnityEngine.Object).IsAssignableFrom(fieldType))
        {
            return null;
        }

        return Activator.CreateInstance(fieldType);
    }

    private static void EnsureScanned()
    {
        if (_cache != null)
        {
            return;
        }

        var typesByFullName = new Dictionary<string, Type>();
        var shortNameCounts = new Dictionary<string, int>();

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch
            {
                // A handful of loaded assemblies throw (typically ReflectionTypeLoadException) from
                // GetTypes() if one of their own referenced assemblies can't resolve - see
                // DebugModCompat's matching note on the same hazard. Skip that assembly's action types
                // rather than losing every other assembly's for one bad reference.
                continue;
            }

            foreach (Type type in types)
            {
                if (type.IsAbstract || type.FullName == null || !typeof(FsmStateAction).IsAssignableFrom(type))
                {
                    continue;
                }

                if (type.GetConstructor(Type.EmptyTypes) == null)
                {
                    continue;
                }

                typesByFullName[type.FullName] = type;
                shortNameCounts[type.Name] = shortNameCounts.TryGetValue(type.Name, out int count) ? count + 1 : 1;
            }
        }

        _typesByFullName = typesByFullName;
        _cache = typesByFullName.Values
            .Select(type => new ActionTypeEntry(
                shortNameCounts[type.Name] > 1 ? type.FullName! : type.Name,
                type.FullName!))
            .OrderBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
