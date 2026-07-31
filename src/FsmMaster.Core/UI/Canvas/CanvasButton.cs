// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;

namespace FsmMaster;

// Clickable button - background image + centered label + a border, plus a hover-highlight border
// shown only while the pointer is over it. Each button owns its own hover-border child instance.
internal class CanvasButton : CanvasImage
{
    private readonly CanvasText _text;
    private readonly CanvasBorder _hoverBorder;
    private bool _toggled;
    private float? _labelWidth;

    // Rebuilt only when the own border is added/removed (RebuildOwnChildList) rather than on every
    // ChildList() call - see CanvasNode.ChildList's own comment on why a yield-return version of this
    // was a continuous per-frame GC source.
    private CanvasNode[] _ownChildList = ArrayPolyfill.Empty<CanvasNode>();

    public CanvasText Text => _text;

    public event Action? OnClicked;

    // Colors Toggled below swaps Tint between - default to the shared normal/active palette so every
    // existing caller (which never touches these) keeps its current look. A caller that wants a fixed
    // background regardless of toggle state (e.g. the tab strip's minimize button, styled to match its
    // sibling close button) sets both to the same color instead.
    public Color NormalTint { get; set; }
    public Color ToggledTint { get; set; }

    // Narrows the label alone, leaving the button (its background, border and click area) full size, so a
    // centered label centers in that narrower width instead of in the whole button. For a button whose
    // right end is overlaid with something else - a bool row's variable-reference tag - the label would
    // otherwise centre itself under that overlay. Null, the default, keeps the label the button's own
    // width; can be set before or after Size, whichever the caller finds convenient.
    public float? LabelWidth
    {
        get => _labelWidth;
        set
        {
            _labelWidth = value;
            ApplyLabelSize();
        }
    }

    public bool Toggled
    {
        get => _toggled;
        set
        {
            if (_toggled != value)
            {
                _toggled = value;
                Tint = _toggled ? ToggledTint : NormalTint;
            }
        }
    }

    protected override bool Interactable => true;

    public CanvasButton(string name, UICommon ui) : base(name, ui)
    {
        NormalTint = ui.ButtonNormal;
        ToggledTint = ui.ButtonActive;
        Tint = NormalTint;
        AddBorder(ui.PanelBorder);

        _text = new CanvasText("Label", ui) { Alignment = TextAnchor.MiddleCenter };
        _text.Parent = this;

        _hoverBorder = new CanvasBorder("HoverBorder", ui, ui.AccentColor) { ActiveSelf = false };
        _hoverBorder.Parent = this;

        RebuildOwnChildList();
    }

    public override CanvasBorder AddBorder(Color color)
    {
        CanvasBorder result = base.AddBorder(color);
        RebuildOwnChildList();
        return result;
    }

    public override void RemoveBorder()
    {
        base.RemoveBorder();
        RebuildOwnChildList();
    }

    // _text/_hoverBorder are still null the first time this runs - AddBorder(ui.PanelBorder) in the
    // constructor above triggers this via the override before either field is assigned. Skipped there;
    // the constructor's own trailing call (after both are constructed) builds the real combined list.
    private void RebuildOwnChildList()
    {
        if (_text == null || _hoverBorder == null)
        {
            return;
        }

        _ownChildList = Border != null
            ? new CanvasNode[] { Border, _hoverBorder, _text }
            : new CanvasNode[] { _hoverBorder, _text };
    }

    protected override IEnumerable<CanvasNode> ChildList() => _ownChildList;

    protected override void OnUpdateSize()
    {
        base.OnUpdateSize();
        ApplyLabelSize();
        _hoverBorder.Size = Size;
    }

    // Drops the hover highlight without waiting for the PointerExit that normally clears it. A recycled
    // widget (see CanvasVirtualRowList) can be hidden - or have the popup it lives in closed - while the
    // pointer is still over it, in which case that exit event never arrives at all and the highlight would
    // simply reappear the next time the widget is shown, on whatever row it has been rebound to since.
    public void ClearHover() => _hoverBorder.ActiveSelf = false;

    private void ApplyLabelSize() => _text.Size = new Vector2(_labelWidth ?? Size.x, Size.y);

    public override void Build(Transform? rootParent = null)
    {
        base.Build(rootParent);

        AddEventTrigger(EventTriggerType.PointerClick, (PointerEventData _) => OnClicked?.Invoke());
        AddEventTrigger(EventTriggerType.PointerEnter, (PointerEventData _) => _hoverBorder.ActiveSelf = true);
        AddEventTrigger(EventTriggerType.PointerExit, (PointerEventData _) => _hoverBorder.ActiveSelf = false);
    }
}
