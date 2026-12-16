// SPDX-License-Identifier: EUPL-1.2
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// Top-of-screen progress readout for the few operations that take long enough to need one - today just
// the content-bundle template load (see FsmMasterPlugin.LoadAllCatalogTemplates), which reads dozens of
// bundles off disk and cannot finish in a frame.
//
// Deliberately not a panel in the same sense as the others: it is not dockable, draggable, resizable or
// persisted, it has no layout config, and it is not part of the overlay's show/hide. It appears while
// something is running and disappears when that finishes, which is the whole of its behaviour. It is
// also not gated on the overlay being open - work started from a hotkey has to be able to report itself
// whether or not the UI happens to be up.
//
// Centred horizontally and pinned near the top because that is the one region nothing else here uses:
// the right panel owns the right edge, the monitor the bottom-right, and the graph the middle.
internal sealed class FsmProgressBar : CanvasPanel
{
    private const int BarWidth = 420;
    private const int BarHeight = 38;
    private const int TopMargin = 14;
    private const float LabelHeightDesign = 18f;
    private const float TrackHeightDesign = 8f;
    private const float PaddingDesign = 6f;

    private static float LabelHeight => UICommon.ScaleHeight(LabelHeightDesign);
    private static float TrackHeight => UICommon.ScaleHeight(TrackHeightDesign);
    private static float Padding => UICommon.ScaleWidth(PaddingDesign);

    private readonly UICommon _ui;
    private readonly CanvasImage _background;
    private readonly CanvasImage _track;
    private readonly CanvasImage _fill;
    private readonly CanvasText _label;

    private int _lastScreenWidth = -1;
    private int _lastScreenHeight = -1;
    private float _fraction;

    public FsmProgressBar(UICommon ui) : base("FsmProgressBar")
    {
        _ui = ui;

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        _background.AddBorder(ui.PanelBorder);

        _label = Add(new CanvasText("Label", ui) { Text = "" });
        _label.Font = ui.HeaderFont;
        _label.FontStyle = FontStyle.Bold;
        _label.Alignment = TextAnchor.MiddleCenter;

        // The unfilled remainder is drawn as its own image rather than left as background: the fill has
        // to read as a proportion of something, and the panel background alone gives it no extent to be
        // a proportion of.
        _track = Add(new CanvasImage("Track", ui) { Tint = ui.PanelBorder });
        _fill = Add(new CanvasImage("Fill", ui) { Tint = ui.AccentColor });

        ActiveSelf = false;

        Reposition();
        Layout();

        OnUpdate += ReflowOnResolutionChange;
    }

    // Shows the bar at zero progress. Safe to call while it is already showing - that just relabels it,
    // which is what a second operation starting behind the first should look like.
    public void Show(string label)
    {
        _label.Text = label;
        _fraction = 0f;
        ActiveSelf = true;
        Reposition();
        Layout();
    }

    // fraction is clamped rather than trusted: a caller counting items it is still discovering can
    // legitimately produce a ratio above one for a frame, and a fill wider than its track reads as a
    // bug rather than as progress.
    public void SetProgress(float fraction, string label)
    {
        _fraction = Mathf.Clamp01(fraction);
        _label.Text = label;
        Layout();
    }

    public void Hide()
    {
        ActiveSelf = false;
        _fraction = 0f;
        _label.Text = "";
    }

    private void ReflowOnResolutionChange()
    {
        if (Screen.width == _lastScreenWidth && Screen.height == _lastScreenHeight)
        {
            return;
        }

        Reposition();
        Layout();
    }

    private void Reposition()
    {
        _lastScreenWidth = Screen.width;
        _lastScreenHeight = Screen.height;

        Size = new Vector2(UICommon.ScaleWidth(BarWidth), UICommon.ScaleHeight(BarHeight));
        LocalPosition = new Vector2(
            Mathf.Max(0f, (Screen.width - Size.x) * 0.5f),
            UICommon.ScaleHeight(TopMargin));
    }

    private void Layout()
    {
        _background.Size = Size;

        _label.LocalPosition = new Vector2(Padding, Padding * 0.5f);
        _label.Size = new Vector2(Mathf.Max(0f, Size.x - (Padding * 2f)), LabelHeight);

        float trackWidth = Mathf.Max(0f, Size.x - (Padding * 2f));
        float trackY = Size.y - TrackHeight - Padding;
        _track.LocalPosition = new Vector2(Padding, trackY);
        _track.Size = new Vector2(trackWidth, TrackHeight);

        _fill.LocalPosition = new Vector2(Padding, trackY);
        _fill.Size = new Vector2(trackWidth * _fraction, TrackHeight);
    }
}
