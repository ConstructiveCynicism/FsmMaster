// SPDX-License-Identifier: EUPL-1.2
namespace FsmMaster;

// IFsmGraphPerformanceConfig wrapper over FsmMasterGlobalSettings' LineStyle/BoxStyle properties.
//
// Generation is bumped by this class's own setters rather than by a loader settings-changed event: the
// old Modding API's GlobalSettings has no live in-game settings UI on this loader generation (see
// BRANCH_OVERVIEW.md) to raise one. That leaves two ways these values change: a hand-edited settings
// JSON, which only takes effect on the next start and so needs no cache busting at all, and the
// in-game Preferences dialog (FsmPreferencesDialog), which writes straight through these setters
// mid-session. FsmGraphOverlay caches its node/pseudo-node chrome buffer across frames keyed partly on
// this counter, so without the bump a box-style change made from that dialog would only show up once
// some unrelated pan/zoom/selection change happened to invalidate the cache anyway. This is the only
// in-game settings surface this loader has at all, which is a large part of why that dialog exists.
internal sealed class HK1221GraphPerformanceConfig : IFsmGraphPerformanceConfig
{
    public IFsmConfigValue<GraphLineStyle> LineStyle { get; }
    public IFsmConfigValue<GraphBoxStyle> BoxStyle { get; }
    public IFsmConfigValue<bool> DiagnosticsEnabled { get; }

    public int Generation { get; private set; }

    public HK1221GraphPerformanceConfig(FsmMasterGlobalSettings settings)
    {
        LineStyle = new FieldConfigValue<GraphLineStyle>(() => settings.LineStyle, v =>
        {
            settings.LineStyle = v;
            Generation++;
        });

        BoxStyle = new FieldConfigValue<GraphBoxStyle>(() => settings.BoxStyle, v =>
        {
            settings.BoxStyle = v;
            Generation++;
        });

        // No bump: none of the graph's cached geometry depends on whether the profiler is running, and
        // GraphProfiler/LeakProfiler both read the flag live.
        DiagnosticsEnabled = new FieldConfigValue<bool>(() => settings.GraphDiagnostics, v => settings.GraphDiagnostics = v);
    }
}
