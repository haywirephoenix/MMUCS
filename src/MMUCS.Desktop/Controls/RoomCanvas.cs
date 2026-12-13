using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using SkiaSharp;

namespace MMUCS.Desktop.Controls;

/// <summary>
/// A decoded object image placed in the room, plus (for image-less hotspots) the frame of the
/// costumed actor that stands there, with its top-left corner in room coordinates.
/// </summary>
/// <summary>A costume frame being played elsewhere (the Costume viewer), drawn in place of <paramref name="Target"/>'s costume.</summary>
public sealed record LiveCostume(RoomObject Target, SKImage Image, int X, int Y, float Scale = 1, int ZPlane = 0, CostumeHiRes HiRes = null);

/// <summary>
/// A costume frame's hi-res mod cels, drawn at their resolution as the game window draws them: <paramref name="Image"/> is the
/// frame's picture with holes where they cover (null when they cover it whole), <paramref name="Layer"/> the cels over it.
/// The frame's whole picture (the cels brought down to game pixels) stays the layer's, for picking and sizing.
/// </summary>
public sealed record CostumeHiRes(SKImage Image, HiResActor Layer);

/// <param name="CostumeDepth">The actor's y before elevation (<see cref="MMUCS.Core.Scumm.RoomActor.SortY"/>): SCUMM draws actors in order of it, lowest first.</param>
/// <param name="CostumeActor">The actor number, which breaks ties in that order.</param>
/// <param name="CostumeScale">The actor's scale as a factor; <see cref="CostumeX"/>/<see cref="CostumeY"/> are the scaled image's corner.</param>
public sealed record RoomObjectLayer(RoomObject Object, SKImage Image, SKImage CostumeImage = null, int CostumeX = 0, int CostumeY = 0,
    bool IsActorOnly = false, int CostumeDepth = 0, int CostumeActor = 0, float CostumeScale = 1, int CostumeZPlane = 0,
    int? ImageX = null, int? ImageY = null, HiResImage HiRes = null, CostumeHiRes CostumeHiRes = null)
{
    // HiRes: a hi-res mod's picture drawn in place of Image, which stays the game's for picking and sizing.
    /// <summary>Where the image goes in the room: the object's place, unless a mod's image says otherwise.</summary>
    public int X => ImageX ?? Object.X;
    public int Y => ImageY ?? Object.Y;
}

/// <summary>
/// Room viewer: background, object images, object bounds (hotspots), walkbox polygons and room bounds.
/// Overlay strokes are drawn in screen space so they stay 1px-crisp at any zoom level.
/// </summary>
public sealed class RoomCanvas : SkiaViewport
{
    public static readonly StyledProperty<SKImage> BackgroundImageProperty =
        AvaloniaProperty.Register<RoomCanvas, SKImage>(nameof(BackgroundImage));
    /// <summary>A hi-res mod's picture of the room's own background, drawn in its place while it's the background shown; or null.</summary>
    public static readonly StyledProperty<HiResImage> HiResBackgroundProperty =
        AvaloniaProperty.Register<RoomCanvas, HiResImage>(nameof(HiResBackground));
    public HiResImage HiResBackground { get => GetValue(HiResBackgroundProperty); set => SetValue(HiResBackgroundProperty, value); }
    public static readonly StyledProperty<IReadOnlyList<RoomObjectLayer>> ObjectLayersProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlyList<RoomObjectLayer>>(nameof(ObjectLayers));
    public static readonly StyledProperty<IReadOnlyList<Walkbox>> WalkboxesProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlyList<Walkbox>>(nameof(Walkboxes));
    public static readonly StyledProperty<Size> RoomSizeProperty =
        AvaloniaProperty.Register<RoomCanvas, Size>(nameof(RoomSize));
    public static readonly StyledProperty<RoomObject> SelectedObjectProperty =
        AvaloniaProperty.Register<RoomCanvas, RoomObject>(nameof(SelectedObject), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowBackgroundProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowBackground), true);
    public static readonly StyledProperty<bool> ShowObjectsProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowObjects), true);
    public static readonly StyledProperty<bool> ShowHotspotsProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowHotspots));
    public static readonly StyledProperty<bool> ShowWalkboxesProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowWalkboxes));
    public static readonly StyledProperty<bool> ShowLabelsProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowLabels), true);
    public static readonly StyledProperty<bool> ShowBoundsProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowBounds));
    public static readonly StyledProperty<bool> ShowSelectionOutlineProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowSelectionOutline), true);
    /// <summary>The selection outline's colour (alpha included); styled in App.axaml.</summary>
    public static readonly StyledProperty<Color> SelectionOutlineColorProperty =
        AvaloniaProperty.Register<RoomCanvas, Color>(nameof(SelectionOutlineColor)); // set in ControlStyles.axaml
    /// <summary>The selection outline's width in screen pixels (not scaled by zoom); styled in App.axaml.</summary>
    public static readonly StyledProperty<double> SelectionOutlineThicknessProperty =
        AvaloniaProperty.Register<RoomCanvas, double>(nameof(SelectionOutlineThickness), 2);

    /// <summary>When the background is a full-width object image, that object (gives its position).</summary>
    public static readonly StyledProperty<RoomObject> BackgroundObjectProperty =
        AvaloniaProperty.Register<RoomCanvas, RoomObject>(nameof(BackgroundObject));

    public static readonly StyledProperty<IReadOnlySet<RoomObject>> VisibleObjectsProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlySet<RoomObject>>(nameof(VisibleObjects));

    /// <summary>
    /// While true the canvas keeps showing what it last drew, so a room switch swaps the whole picture
    /// at once instead of showing the new room's size or overlays over the old background for a frame.
    /// </summary>
    public static readonly StyledProperty<bool> HoldSceneProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(HoldScene));

    /// <summary>The room's z-plane masks (index 0 = plane 1), opaque where they hide actors; null for none.</summary>
    public static readonly StyledProperty<IReadOnlySet<RoomObject>> ToggledObjectsProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlySet<RoomObject>>(nameof(ToggledObjects));

    public static readonly StyledProperty<bool> CoveredProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(Covered));

    public static readonly StyledProperty<IReadOnlyList<ImageSet>> ImageSetsProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlyList<ImageSet>>(nameof(ImageSets));

    public static readonly StyledProperty<IReadOnlyList<SKImage>> ZMasksProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlyList<SKImage>>(nameof(ZMasks));

    /// <summary>Every selected object (the Objects panel's multi-selection), outlined like the current one.</summary>
    public static readonly StyledProperty<IReadOnlySet<RoomObject>> SelectedObjectsProperty =
        AvaloniaProperty.Register<RoomCanvas, IReadOnlySet<RoomObject>>(nameof(SelectedObjects));

    /// <summary>Whether actors are cut by their z-plane.</summary>
    public static readonly StyledProperty<bool> MaskActorsProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(MaskActors), true);

    /// <summary>The z-plane overlay: -1 none, 0 every plane, N plane N.</summary>
    public static readonly StyledProperty<int> ZPlaneOverlayProperty =
        AvaloniaProperty.Register<RoomCanvas, int>(nameof(ZPlaneOverlay), -1);

    public static readonly StyledProperty<LiveCostume> LiveCostumeProperty =
        AvaloniaProperty.Register<RoomCanvas, LiveCostume>(nameof(LiveCostume));

    public static readonly StyledProperty<bool> ShowFullScreenObjectsProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(ShowFullScreenObjects));

    /// <summary>The object whose image the move tool drags (a mod's image, whose Position can change), or null.</summary>
    public static readonly StyledProperty<RoomObject> MovableObjectProperty =
        AvaloniaProperty.Register<RoomCanvas, RoomObject>(nameof(MovableObject));
    public RoomObject MovableObject { get => GetValue(MovableObjectProperty); set => SetValue(MovableObjectProperty, value); }

    /// <summary>The move tool drags the Costume viewer's cel in place (<see cref="LiveCostume"/>; a mod cel's Position can change).</summary>
    public static readonly StyledProperty<bool> MoveLiveCostumeProperty =
        AvaloniaProperty.Register<RoomCanvas, bool>(nameof(MoveLiveCostume));
    public bool MoveLiveCostume { get => GetValue(MoveLiveCostumeProperty); set => SetValue(MoveLiveCostumeProperty, value); }

    /// <summary>The move tool dragged (or the arrow keys nudged) what it's on by so many of the Position's pixels.</summary>
    public event Action<int, int> MovedBy;

    public static readonly DirectProperty<RoomCanvas, string> HoverTextProperty =
        AvaloniaProperty.RegisterDirect<RoomCanvas, string>(nameof(HoverText), o => o.HoverText);

    public SKImage BackgroundImage { get => GetValue(BackgroundImageProperty); set => SetValue(BackgroundImageProperty, value); }
    public IReadOnlyList<RoomObjectLayer> ObjectLayers { get => GetValue(ObjectLayersProperty); set => SetValue(ObjectLayersProperty, value); }
    public IReadOnlyList<Walkbox> Walkboxes { get => GetValue(WalkboxesProperty); set => SetValue(WalkboxesProperty, value); }
    public Size RoomSize { get => GetValue(RoomSizeProperty); set => SetValue(RoomSizeProperty, value); }
    public RoomObject SelectedObject { get => GetValue(SelectedObjectProperty); set => SetValue(SelectedObjectProperty, value); }
    public bool ShowBackground { get => GetValue(ShowBackgroundProperty); set => SetValue(ShowBackgroundProperty, value); }
    public bool ShowObjects { get => GetValue(ShowObjectsProperty); set => SetValue(ShowObjectsProperty, value); }
    public bool ShowHotspots { get => GetValue(ShowHotspotsProperty); set => SetValue(ShowHotspotsProperty, value); }
    public bool ShowWalkboxes { get => GetValue(ShowWalkboxesProperty); set => SetValue(ShowWalkboxesProperty, value); }
    public bool ShowLabels { get => GetValue(ShowLabelsProperty); set => SetValue(ShowLabelsProperty, value); }
    public bool ShowBounds { get => GetValue(ShowBoundsProperty); set => SetValue(ShowBoundsProperty, value); }
    /// <summary>Outline (and label) the selected object(s).</summary>
    public bool ShowSelectionOutline { get => GetValue(ShowSelectionOutlineProperty); set => SetValue(ShowSelectionOutlineProperty, value); }
    public Color SelectionOutlineColor { get => GetValue(SelectionOutlineColorProperty); set => SetValue(SelectionOutlineColorProperty, value); }
    public double SelectionOutlineThickness { get => GetValue(SelectionOutlineThicknessProperty); set => SetValue(SelectionOutlineThicknessProperty, value); }
    /// <summary>Objects whose image is drawn (hidden ones keep their hotspot, so they can be found and shown again).</summary>
    public IReadOnlySet<RoomObject> VisibleObjects { get => GetValue(VisibleObjectsProperty); set => SetValue(VisibleObjectsProperty, value); }
    public bool HoldScene { get => GetValue(HoldSceneProperty); set => SetValue(HoldSceneProperty, value); }
    /// <summary>The Costume viewer's playing frame, shown in place of that costume (Play in place).</summary>
    public LiveCostume LiveCostume { get => GetValue(LiveCostumeProperty); set => SetValue(LiveCostumeProperty, value); }
    /// <summary>
    /// The sets every image in the other properties belongs to: each scene holds them while it may be
    /// drawn, so their owner can release them as soon as it stops showing them.
    /// </summary>
    /// <summary>Objects the user toggled on: drawn even when <see cref="ShowFullScreenObjects"/> is off.</summary>
    public IReadOnlySet<RoomObject> ToggledObjects { get => GetValue(ToggledObjectsProperty); set => SetValue(ToggledObjectsProperty, value); }
    /// <summary>Draws the room as black, nothing else: a room still loading while rooms are scrolled through.</summary>
    public bool Covered { get => GetValue(CoveredProperty); set => SetValue(CoveredProperty, value); }
    public IReadOnlyList<ImageSet> ImageSets { get => GetValue(ImageSetsProperty); set => SetValue(ImageSetsProperty, value); }
    public IReadOnlyList<SKImage> ZMasks { get => GetValue(ZMasksProperty); set => SetValue(ZMasksProperty, value); }
    public bool MaskActors { get => GetValue(MaskActorsProperty); set => SetValue(MaskActorsProperty, value); }
    public IReadOnlySet<RoomObject> SelectedObjects { get => GetValue(SelectedObjectsProperty); set => SetValue(SelectedObjectsProperty, value); }

    /// <summary>A Ctrl- or Shift-click on an object: the view adds it to or toggles it in the selection.</summary>
    public event Action<RoomObject, KeyModifiers> ObjectModifierClicked;
    public int ZPlaneOverlay { get => GetValue(ZPlaneOverlayProperty); set => SetValue(ZPlaneOverlayProperty, value); }

    /// <summary>Raised on a right-click (not a right-drag) with the object under the pointer, or null.</summary>
    public event Action<RoomObject> ObjectContextRequested;

    public RoomObject BackgroundObject { get => GetValue(BackgroundObjectProperty); set => SetValue(BackgroundObjectProperty, value); }
    /// <summary>Draw full-width (640px) object images even over a background; otherwise only when selected.</summary>
    public bool ShowFullScreenObjects { get => GetValue(ShowFullScreenObjectsProperty); set => SetValue(ShowFullScreenObjectsProperty, value); }

    private string _hoverText;
    public string HoverText { get => _hoverText; private set => SetAndRaise(HoverTextProperty, ref _hoverText, value); }

    static RoomCanvas()
    {
        AffectsRender<RoomCanvas>(
            BackgroundImageProperty, HiResBackgroundProperty, ObjectLayersProperty, WalkboxesProperty, SelectedObjectProperty,
            ShowBackgroundProperty, ShowObjectsProperty, ShowHotspotsProperty, ShowWalkboxesProperty,
            ShowLabelsProperty, ShowBoundsProperty, ShowFullScreenObjectsProperty, BackgroundObjectProperty, VisibleObjectsProperty, LiveCostumeProperty,
            ZMasksProperty, ImageSetsProperty, CoveredProperty, ToggledObjectsProperty, MaskActorsProperty, ZPlaneOverlayProperty, SelectedObjectsProperty, ShowSelectionOutlineProperty,
            SelectionOutlineColorProperty, SelectionOutlineThicknessProperty, MovableObjectProperty, MoveLiveCostumeProperty);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == MovableObjectProperty || change.Property == MoveLiveCostumeProperty) && _move != null)
        {
            _move = null; // what was being dragged can't move any more
            Cursor = Cursor.Default;
        }

        if (change.Property == SelectionOutlineColorProperty || change.Property == SelectionOutlineThicknessProperty)
        {
            _selectStroke = null; // rebuilt on the next scene
        }

        if (change.Property == CoveredProperty && Covered)
        {
            ContentChanged(); // the black takes the new room's size and framing, even mid-hold
            return;
        }

        if (change.Property == HoldSceneProperty)
        {
            if (!HoldScene)
            {
                ContentChanged(); // re-fit to the new content and draw it
            }

            return;
        }
        if (HoldScene)
        {
            return; // applied when the hold ends
        }

        if (change.Property == RoomSizeProperty || change.Property == BackgroundImageProperty
            || change.Property == ObjectLayersProperty || change.Property == BackgroundObjectProperty)
        {
            ContentChanged();
        }
    }

    protected override Size ContentSize
    {
        get
        {
            var s = RoomSize;
            if (s.Width > 0 && s.Height > 0)
            {
                return s;
            }

            var bg = BackgroundImage;
            if (bg != null)
            {
                var o = BackgroundObject;
                return new Size((o?.X ?? 0) + bg.Width, (o?.Y ?? 0) + bg.Height);
            }

            // Background-less rooms (e.g. the icons/inventory library): fit to the objects' extent.
            double w = 0, h = 0;
            foreach (var l in ObjectLayers ?? [])
            {
                if (l.Image == null)
                {
                    continue;
                }

                w = Math.Max(w, l.X + l.Image.Width);
                h = Math.Max(h, l.Y + l.Image.Height);
            }
            return w > 0 && h > 0 ? new Size(w, h) : default;
        }
    }

    // A covered room draws only black, so it needn't hold the old room's frame (and a slow switch can cover it).
    protected override bool HoldFrame => HoldScene && !Covered;

    private SKPaint _selectStroke;

    /// <summary>The selection outline paint, built from the styled colour and thickness (kept until they change).</summary>
    private SKPaint SelectStroke
    {
        get
        {
            if (_selectStroke != null)
            {
                return _selectStroke;
            }

            var c = SelectionOutlineColor;
            // Not disposed when replaced: a scene already handed out may still draw with it.
            return _selectStroke = new SKPaint
            {
                Color = new SKColor(c.R, c.G, c.B, c.A), Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)Math.Max(0, SelectionOutlineThickness), IsAntialias = false,
            };
        }
    }

    protected override IViewportScene CreateScene() => new Scene(
        ShowBackground ? BackgroundImage : null,
        ShowBackground ? HiResBackground : null,
        ObjectLayers, // per-object visibility (incl. the View menu's Objects toggle) is in VisibleObjects
        ObjectLayers,
        ShowWalkboxes ? Walkboxes : null,
        ShowSelectionOutline ? SelectedObject : null,
        ShowHotspots,
        ShowLabels,
        ShowBounds,
        ContentSize,
        ShowFullScreenObjects,
        BackgroundObject,
        VisibleObjects,
        LiveCostume,
        MaskActors ? ZMasks : null,
        ZPlaneOverlay >= 0 ? ZMasks : null,
        ZPlaneOverlay,
        ShowSelectionOutline ? SelectedObjects : null,
        SelectStroke,
        _paints ??= new OverlayPaints(this),
        ImageSets,
        Covered,
        ToggledObjects,
        CurrentMoveTarget(),
        _move is { Pending: false } m ? m.Handle : _hotHandle,
        _move is { Pending: false });

    private OverlayPaints _paints;

    protected override void OnThemeColorsChanged() => _paints = null;

    /// <summary>
    /// The overlay colours from Styles/Colors.axaml, as paints. Rebuilt on a theme change; not disposed
    /// when replaced, since a scene already handed out may still draw with them.
    /// </summary>
    private sealed class OverlayPaints
    {
        public readonly SKPaint HotspotFill, HotspotStroke, BoxFill, BoxStroke, BoundsStroke, LabelPaint, LabelShadow, BoxLabelPaint;
        public readonly SKColor MoveX, MoveY, MoveBoth, MoveActive, MoveFrame;
        /// <summary>Plane 1 to 7.</summary>
        public readonly SKColor[] PlaneColors;

        public OverlayPaints(Avalonia.Controls.Control c)
        {
            HotspotFill = new() { Color = c.FindSKColor("RoomHotspotFillBrush"), Style = SKPaintStyle.Fill };
            HotspotStroke = new() { Color = c.FindSKColor("RoomHotspotStrokeBrush"), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
            BoxFill = new() { Color = c.FindSKColor("RoomWalkboxFillBrush"), Style = SKPaintStyle.Fill, IsAntialias = true };
            BoxStroke = new() { Color = c.FindSKColor("RoomWalkboxStrokeBrush"), Style = SKPaintStyle.Stroke, StrokeWidth = 1.25f, IsAntialias = true };
            BoundsStroke = new() { Color = c.FindSKColor("RoomBoundsBrush"), Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
            LabelPaint = new() { Color = c.FindSKColor("RoomLabelBrush"), IsAntialias = true };
            LabelShadow = new() { Color = c.FindSKColor("RoomLabelShadowBrush"), IsAntialias = true };
            BoxLabelPaint = new() { Color = c.FindSKColor("RoomWalkboxLabelBrush"), IsAntialias = true };
            MoveX = c.FindSKColor("RoomMoveXBrush");
            MoveY = c.FindSKColor("RoomMoveYBrush");
            MoveBoth = c.FindSKColor("RoomMoveBothBrush");
            MoveActive = c.FindSKColor("RoomMoveActiveBrush");
            MoveFrame = c.FindSKColor("RoomMoveFrameBrush");
            PlaneColors = new SKColor[7];
            for (int i = 0; i < PlaneColors.Length; i++)
            {
                PlaneColors[i] = c.FindSKColor($"RoomZPlane{i + 1}Brush");
            }
        }
    }

    protected override void OnContentClicked(Point p, PointerPressedEventArgs e)
    {
        SelectAt(p, e.KeyModifiers);
        e.Handled = true;
    }

    /// <summary>A click at <paramref name="p"/> (in the room): selects what's under it, or with Ctrl / Shift adds or takes it away.</summary>
    private void SelectAt(Point p, KeyModifiers keys)
    {
        var mods = keys & (KeyModifiers.Control | KeyModifiers.Meta | KeyModifiers.Shift);
        var hits = HitTestObjects(p);
        if (mods != KeyModifiers.None)
        {
            // Ctrl / Shift: the topmost thing under the pointer joins or leaves the selection.
            if (hits.Count > 0)
            {
                ObjectModifierClicked?.Invoke(hits[0], mods);
            }
        }
        else
        {
            // Clicking what's already selected goes through to the next thing under it (then back to the top).
            int at = SelectedObject == null ? -1 : hits.IndexOf(SelectedObject);
            SelectedObject = hits.Count == 0 ? null : hits[(at + 1) % hits.Count];
        }
    }

    // ── Move tool ────────────────────────────────────────────────────────────

    /// <summary>A part of the move tool: the centre square or the image itself moves both ways, an arrow one.</summary>
    internal enum MoveHandle { None, Both, X, Y }

    /// <summary>
    /// What the move tool is on: <see cref="MovableObject"/>'s image, or the Costume viewer's cel in place
    /// (<see cref="LiveCostume"/>); <see cref="Rect"/> where it's drawn in the room, <see cref="Scale"/> room pixels
    /// to one of the Position's, <see cref="Readout"/> written by it while it moves.
    /// </summary>
    internal sealed record MoveTarget(object Key, SKRect Rect, float Scale, string Readout);

    /// <summary>
    /// A move under way, from <see cref="Start"/> (in the control), so many of the Position's pixels
    /// <see cref="Moved"/> so far. <see cref="Pending"/>: pressed on the image itself, a click until it drags.
    /// </summary>
    private sealed record MoveDrag(object Key, MoveHandle Handle, Point Start, float Scale, bool Pending, (int X, int Y) Moved);

    /// <summary>What a drag of the Costume viewer's cel in place is keyed by (its frames change as it moves).</summary>
    private static readonly object LiveKey = new();

    private MoveDrag _move;
    private IPointer _movePointer;
    private MoveHandle _hotHandle;

    // The tool's size on screen, whatever the zoom.
    private const float ArrowLength = 56, CentreHalf = 7, HeadLength = 11, HeadHalf = 6, Grab = 6;

    /// <summary>What the move tool is on, while it's drawn; else null.</summary>
    private MoveTarget CurrentMoveTarget()
    {
        if (Covered || HoldScene) return null;
        if (MoveLiveCostume && LiveCostume is { Image: { } live } costume)
        {
            float scale = costume.Scale <= 0 ? 1 : costume.Scale;
            var rect = new SKRect(costume.X, costume.Y, costume.X + live.Width * scale, costume.Y + live.Height * scale);
            string moved = _move is { Key: var k } m && ReferenceEquals(k, LiveKey) ? $"moved {m.Moved.X:+0;-0;0}, {m.Moved.Y:+0;-0;0}" : null;
            return new MoveTarget(LiveKey, rect, scale, moved);
        }
        if (MovableObject is not { } obj || !ShowObjects || ReferenceEquals(obj, BackgroundObject)) return null;
        if (VisibleObjects is { } visible && !visible.Contains(obj)) return null;
        var layer = ObjectLayers?.FirstOrDefault(l => ReferenceEquals(l.Object, obj) && !l.IsActorOnly && l.Image != null);
        if (layer == null || (layer.Image.Width >= 640 && !ShowFullScreenObjects && ToggledObjects?.Contains(obj) != true)) return null;
        return new MoveTarget(obj, new SKRect(layer.X, layer.Y, layer.X + layer.Image.Width, layer.Y + layer.Image.Height), 1, $"{layer.X}, {layer.Y}");
    }

    /// <summary>Whether a press at <paramref name="p"/> (in the room) is on the target's image itself, topmost there.</summary>
    private bool OnTargetImage(MoveTarget target, Point p)
    {
        if (ReferenceEquals(target.Key, LiveKey))
        {
            var live = LiveCostume;
            return live?.Image != null && Opaque(live.Image, (p.X - live.X) / target.Scale, (p.Y - live.Y) / target.Scale);
        }
        return ReferenceEquals(HitTestObject(p), target.Key);
    }

    /// <summary>The tool's centre on screen: the middle of what it moves.</summary>
    private static SKPoint MoveOrigin(in ViewTransform view, SKRect r) => view.Map(r.MidX, r.MidY);

    /// <summary>The tool's handle at <paramref name="p"/> (in the control), if any.</summary>
    private MoveHandle HandleAt(Point p, MoveTarget target)
    {
        var o = MoveOrigin(View, target.Rect);
        double dx = p.X - o.X, dy = p.Y - o.Y;
        if (Math.Abs(dx) <= CentreHalf + 2 && Math.Abs(dy) <= CentreHalf + 2) return MoveHandle.Both;
        if (dx > CentreHalf && dx <= ArrowLength + HeadLength + 2 && Math.Abs(dy) <= Grab) return MoveHandle.X;
        if (dy > CentreHalf && dy <= ArrowLength + HeadLength + 2 && Math.Abs(dx) <= Grab) return MoveHandle.Y;
        return MoveHandle.None;
    }

    private static Cursor CursorFor(MoveHandle handle) => handle switch
    {
        MoveHandle.X => new Cursor(StandardCursorType.SizeWestEast),
        MoveHandle.Y => new Cursor(StandardCursorType.SizeNorthSouth),
        MoveHandle.Both => new Cursor(StandardCursorType.SizeAll),
        _ => Cursor.Default,
    };

    /// <summary>Moves the drag to <paramref name="x"/>,<paramref name="y"/> of the Position's pixels from where it began.</summary>
    private void MoveTo(MoveDrag m, int x, int y)
    {
        if (m.Moved == (x, y)) return;
        _move = m with { Moved = (x, y) };
        MovedBy?.Invoke(x - m.Moved.X, y - m.Moved.Y);
    }

    private void EndMove(IPointer pointer)
    {
        _move = null;
        _movePointer = null;
        pointer?.Capture(null);
        Cursor = CursorFor(_hotHandle);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsLeftButtonPressed && e.ClickCount == 1 && !IsSpaceHeld && CurrentMoveTarget() is { } target)
        {
            var p = e.GetPosition(this);
            var handle = HandleAt(p, target);
            // Pressed on the image itself (no Ctrl / Shift): a drag moves it, a click selects as ever.
            bool body = handle == MoveHandle.None
                && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta | KeyModifiers.Shift)) == 0
                && OnTargetImage(target, View.Unmap(p));
            if (handle != MoveHandle.None || body)
            {
                Focus();
                _move = new MoveDrag(target.Key, body ? MoveHandle.Both : handle, p, target.Scale, body, (0, 0));
                e.Pointer.Capture(this);
                _movePointer = e.Pointer;
                if (!body) Cursor = CursorFor(handle);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }
        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_move is { } m)
        {
            if (m.Pending)
            {
                if (Math.Abs(p.X - m.Start.X) <= 3 && Math.Abs(p.Y - m.Start.Y) <= 3) return;
                _move = m = m with { Pending = false };
                Cursor = CursorFor(MoveHandle.Both);
            }
            double dx = (p.X - m.Start.X) / Zoom / m.Scale, dy = (p.Y - m.Start.Y) / Zoom / m.Scale;
            var handle = m.Handle;
            // Shift keeps a free move to the way it's gone furthest.
            if (handle == MoveHandle.Both && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) handle = Math.Abs(dx) >= Math.Abs(dy) ? MoveHandle.X : MoveHandle.Y;
            MoveTo(m, handle == MoveHandle.Y ? 0 : (int)Math.Round(dx), handle == MoveHandle.X ? 0 : (int)Math.Round(dy));
            InvalidateVisual();
        }
        else if (!IsPanning)
        {
            var hot = CurrentMoveTarget() is { } target ? HandleAt(p, target) : MoveHandle.None;
            if (hot != _hotHandle)
            {
                _hotHandle = hot;
                Cursor = CursorFor(hot);
                InvalidateVisual();
            }
        }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_move is { } m && e.InitialPressMouseButton == MouseButton.Left)
        {
            if (m.Pending) SelectAt(View.Unmap(m.Start), KeyModifiers.None); // only a click
            EndMove(e.Pointer);
            e.Handled = true;
            return;
        }
        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_move != null) EndMove(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_move is { } m && e.Key == Key.Escape)
        {
            if (!m.Pending) MoveTo(m, 0, 0); // back where the drag began
            EndMove(_movePointer);
            e.Handled = true;
            return;
        }
        // The arrow keys nudge what the tool is on a pixel, ten with Shift.
        if (_move == null && e.Key is Key.Left or Key.Right or Key.Up or Key.Down && CurrentMoveTarget() != null)
        {
            int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
            MovedBy?.Invoke(e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0, e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnContentContextRequested(Point p) => ObjectContextRequested?.Invoke(HitTestObject(p));

    protected override void OnContentHover(Point p)
    {
        var obj = HitTestObject(p);
        string pos = $"{(int)Math.Floor(p.X)}, {(int)Math.Floor(p.Y)}";
        HoverText = obj != null ? $"{pos}  —  {obj}" : pos;
    }

    /// <summary>Topmost, smallest object whose rect contains the point (smallest wins for nested objects).</summary>
    private RoomObject HitTestObject(Point p) => HitTestObjects(p).FirstOrDefault();

    /// <summary>
    /// Everything under a point, topmost first, as it's drawn: actors in reverse draw order (on their
    /// visible pixels: not see-through, not cut by their z-plane), then object images in reverse draw
    /// order (on their visible pixels), then image-less hotspots, smallest first.
    /// </summary>
    private List<RoomObject> HitTestObjects(Point p)
    {
        var result = new List<RoomObject>();
        var layers = ObjectLayers;
        if (layers == null)
        {
            return result;
        }

        var visible = VisibleObjects;
        bool Shown(RoomObject o) => visible == null || visible.Contains(o);
        void Add(RoomObject o) { if (!result.Contains(o)) { result.Add(o); } }

        // Actors, front first: the reverse of SCUMM's draw order.
        foreach (var l in layers.Where(l => l.CostumeImage != null && Shown(l.Object))
                                .OrderByDescending(l => l.CostumeDepth).ThenByDescending(l => l.CostumeActor))
        {
            float s = l.CostumeScale <= 0 ? 1 : l.CostumeScale;
            double ix = (p.X - l.CostumeX) / s, iy = (p.Y - l.CostumeY) / s;
            if (!Opaque(l.CostumeImage, ix, iy))
            {
                continue;
            }

            var masks = MaskActors ? ZMasks : null;
            if (l.CostumeZPlane > 0 && masks != null && l.CostumeZPlane <= masks.Count && Opaque(masks[l.CostumeZPlane - 1], p.X, p.Y))
            {
                continue; // behind the foreground there
            }

            Add(l.Object);
        }

        // Object images, front first (later layers are drawn over earlier ones).
        if (ShowObjects)
        {
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var l = layers[i];
                if (l.Image == null || !Shown(l.Object) || ReferenceEquals(l.Object, BackgroundObject))
                {
                    continue;
                }

                if (l.Image.Width >= 640 && !ShowFullScreenObjects && ToggledObjects?.Contains(l.Object) != true)
                {
                    continue; // not drawn
                }

                if (Opaque(l.Image, p.X - l.X, p.Y - l.Y))
                {
                    Add(l.Object);
                }
            }
        }

        // Hotspots (objects without a drawn image), smallest first, as before.
        foreach (var o in layers.Select(l => l.Object)
                     .Where(o => o.Width > 0 && o.Height > 0 && p.X >= o.X && p.Y >= o.Y && p.X < o.X + o.Width && p.Y < o.Y + o.Height)
                     .OrderBy(o => (double)o.Width * o.Height))
        {
            Add(o);
        }

        return result;
    }

    /// <summary>Whether an image has a visible pixel at (x, y) in its own pixels.</summary>
    private static bool Opaque(SKImage image, double x, double y)
    {
        int px = (int)Math.Floor(x), py = (int)Math.Floor(y);
        if (image == null || px < 0 || py < 0 || px >= image.Width || py >= image.Height)
        {
            return false;
        }

        using var pixmap = image.PeekPixels();
        return pixmap == null || pixmap.GetPixelColor(px, py).Alpha > 0; // not raster: count the box
    }

    private sealed class Scene(SKImage bg, HiResImage hiResBg, IReadOnlyList<RoomObjectLayer> drawLayers, IReadOnlyList<RoomObjectLayer> allLayers,
        IReadOnlyList<Walkbox> boxes, RoomObject selected, bool hotspots, bool labels, bool bounds, Size size, bool fullScreenObjects, RoomObject bgObject, IReadOnlySet<RoomObject> visible, LiveCostume live, IReadOnlyList<SKImage> zMasks,
        IReadOnlyList<SKImage> overlayMasks, int overlayPlane, IReadOnlySet<RoomObject> selectedAll, SKPaint selectStroke, RoomCanvas.OverlayPaints paints,
        IReadOnlyList<ImageSet> imageSets, bool covered, IReadOnlySet<RoomObject> toggled,
        MoveTarget movable, MoveHandle activeHandle, bool moving) : IRetainedScene
    {
        private readonly MoveTarget _movable = movable;
        private readonly MoveHandle _activeHandle = activeHandle;
        private readonly bool _moving = moving;
        private readonly IReadOnlySet<RoomObject> _toggled = toggled;
        private readonly bool _covered = covered;
        private static readonly SKPaint CoverPaint = new() { Color = SKColors.Black };
        // The images below stay alive while a draw operation may still show this scene.
        private readonly IReadOnlyList<ImageSet> _imageSets = imageSets;

        public void Retain()
        {
            if (_imageSets != null) foreach (var set in _imageSets) set.Retain();
        }

        public void Release()
        {
            if (_imageSets != null) foreach (var set in _imageSets) set.Release();
        }

        private readonly SKImage _bg = bg;
        private readonly HiResImage _hiResBg = hiResBg;
        private readonly IReadOnlyList<RoomObjectLayer> _drawLayers = drawLayers;
        private readonly IReadOnlyList<RoomObjectLayer> _allLayers = allLayers;
        private readonly IReadOnlyList<Walkbox> _boxes = boxes;
        private readonly RoomObject _selected = selected;
        private readonly bool _hotspots = hotspots, _labels = labels, _bounds = bounds, _fullScreenObjects = fullScreenObjects;
        private readonly RoomObject _bgObject = bgObject;
        private readonly IReadOnlySet<RoomObject> _visible = visible;
        private readonly LiveCostume _live = live;
        private readonly IReadOnlyList<SKImage> _zMasks = zMasks;
        private readonly IReadOnlyList<SKImage> _overlayMasks = overlayMasks;
        private readonly int _overlayPlane = overlayPlane;
        private readonly IReadOnlySet<RoomObject> _selectedAll = selectedAll;
        private readonly SKPaint _selectStroke = selectStroke;
        private readonly Size _size = size;
        private readonly OverlayPaints _paints = paints;
        private SKPaint HotspotFill => _paints.HotspotFill;
        private SKPaint HotspotStroke => _paints.HotspotStroke;
        private SKPaint BoxFill => _paints.BoxFill;
        private SKPaint BoxStroke => _paints.BoxStroke;
        private SKPaint BoundsStroke => _paints.BoundsStroke;
        private SKPaint LabelPaint => _paints.LabelPaint;
        private SKPaint LabelShadow => _paints.LabelShadow;
        private SKPaint BoxLabelPaint => _paints.BoxLabelPaint;
        private SKColor[] PlaneColors => _paints.PlaneColors;
        private static readonly SKFont LabelFont = new(SKTypeface.Default, 11) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };

        // An alpha-only image is drawn in the paint's colour.
        private static readonly SKPaint PlanePaint = new();

        private RoomScene _room;

        /// <summary>
        /// The content as the player draws a room (<see cref="RoomScene"/>): the chosen background, the objects
        /// shown (toggled off, stale and, unless asked for, full-screen ones left out) in draw order, and the
        /// actors cut by the z-planes, the Costume viewer's playing frame in its actor's place in the order.
        /// </summary>
        private RoomScene Room => _room ??= BuildRoom();

        private RoomScene BuildRoom()
        {
            var objects = new List<SceneObject>();
            var actors = new List<SceneActor>();
            if (_drawLayers != null)
            {
                foreach (var layer in _drawLayers)
                {
                    if (layer.Image == null || ReferenceEquals(layer.Object, _bgObject)) continue; // already the background
                    if (_visible == null || !_visible.Contains(layer.Object)) continue; // toggled off, or not in the current list (stale layers)
                    // Other full-screen (640px) object images would cover the background (in the wrong
                    // palette), so they're drawn only when asked for; the Background spinbox switches to them.
                    if (layer.Image.Width >= 640 && !_fullScreenObjects && _toggled?.Contains(layer.Object) != true) continue;
                    objects.Add(new SceneObject(layer.Object, layer.Image, layer.X, layer.Y, layer.HiRes));
                }

                bool liveDrawn = false;
                foreach (var layer in _drawLayers.Where(l => l.CostumeImage != null))
                {
                    if (_live != null && ReferenceEquals(layer.Object, _live.Target))
                    {
                        // The playing frame, in its actor's place in the order; shown even when its entry is
                        // hidden: it was asked for from the Costume viewer.
                        if (_live.Image != null)
                            actors.Add(Actor(_live.Image, _live.HiRes, _live.X, _live.Y, _live.Scale, _live.ZPlane, layer.CostumeDepth, layer.CostumeActor));
                        liveDrawn = true;
                        continue;
                    }
                    if (_visible == null || !_visible.Contains(layer.Object)) continue;
                    actors.Add(Actor(layer.CostumeImage, layer.CostumeHiRes, layer.CostumeX, layer.CostumeY, layer.CostumeScale, layer.CostumeZPlane, layer.CostumeDepth, layer.CostumeActor));
                }
                // A costume whose usual frame draws nothing has no place in the order: on top.
                if (!liveDrawn && _live?.Image != null)
                    actors.Add(Actor(_live.Image, _live.HiRes, _live.X, _live.Y, _live.Scale, _live.ZPlane, int.MaxValue, int.MaxValue));
            }
            return new RoomScene
            {
                Width = (int)_size.Width, Height = (int)_size.Height,
                Background = _bg, BackgroundX = _bgObject?.X ?? 0, BackgroundY = _bgObject?.Y ?? 0,
                HiResBackground = _bg != null ? _hiResBg : null,
                Objects = objects, Actors = actors, ZMasks = _zMasks ?? [],
            };
        }

        /// <summary>A frame as a scene actor: with hi-res cels, its picture with their holes and their layer over it; else its picture.</summary>
        private static SceneActor Actor(SKImage image, CostumeHiRes hiRes, int x, int y, float scale, int zPlane, int depth, int actor) =>
            hiRes == null ? new SceneActor(image, x, y, scale, zPlane, depth, actor)
                : new SceneActor(hiRes.Image, x, y, scale, zPlane, depth, actor, HiRes: hiRes.Layer);

        /// <summary>The z-planes, tinted, between the scene and the actors: what each plane hides shows through the actors' cut-outs.</summary>
        private void DrawPlanes(SKCanvas canvas)
        {
            for (int k = 0; k < _overlayMasks.Count; k++)
            {
                if (_overlayMasks[k] != null && (_overlayPlane == 0 || _overlayPlane == k + 1))
                {
                    PlanePaint.Color = PlaneColors[k % PlaneColors.Length];
                    canvas.DrawImage(_overlayMasks[k], 0, 0, PlanePaint);
                }
            }
        }

        public void Render(SKCanvas canvas, in ViewTransform view, SKRect viewBounds)
        {
            // ── Content-space pass (pixel art) ──
            canvas.Save();
            canvas.Concat(view.Matrix);
            if (_covered)
            {
                canvas.DrawRect(0, 0, (float)_size.Width, (float)_size.Height, CoverPaint);
                canvas.Restore();
                return;
            }

            Room.Draw(canvas, PickSampling(canvas), _overlayMasks != null && _drawLayers != null ? DrawPlanes : null);
            canvas.Restore();

            // ── Screen-space pass (crisp vector overlays) ──
            if (_boxes != null)
            {
                using var path = new SKPath();
                foreach (var b in _boxes)
                {
                    if (b.IsPlaceholder)
                    {
                        continue;
                    }

                    path.Reset();
                    path.MoveTo(view.Map(b.UpperLeft.X, b.UpperLeft.Y));
                    path.LineTo(view.Map(b.UpperRight.X, b.UpperRight.Y));
                    path.LineTo(view.Map(b.LowerRight.X, b.LowerRight.Y));
                    path.LineTo(view.Map(b.LowerLeft.X, b.LowerLeft.Y));
                    path.Close();
                    canvas.DrawPath(path, BoxFill);
                    canvas.DrawPath(path, BoxStroke);

                    if (_labels)
                    {
                        var c = view.Map(
                            (b.UpperLeft.X + b.UpperRight.X + b.LowerRight.X + b.LowerLeft.X) / 4.0,
                            (b.UpperLeft.Y + b.UpperRight.Y + b.LowerRight.Y + b.LowerLeft.Y) / 4.0);
                        canvas.DrawText(b.Index.ToString(), c.X, c.Y, SKTextAlign.Center, LabelFont, BoxLabelPaint);
                    }
                }
            }

            if (_allLayers != null && (_hotspots || _selected != null || _selectedAll is { Count: > 0 }))
            {
                foreach (var layer in _allLayers)
                {
                    var o = layer.Object;
                    bool isSel = ReferenceEquals(o, _selected) || _selectedAll?.Contains(o) == true;
                    if (!_hotspots && !isSel)
                    {
                        continue;
                    }

                    int w = o.Width > 0 ? o.Width : 100, h = o.Height > 0 ? o.Height : 100;
                    var r = Snap(view.Map(new SKRect(o.X, o.Y, o.X + w, o.Y + h)));

                    if (_hotspots)
                    {
                        canvas.DrawRect(r, HotspotFill);
                        canvas.DrawRect(r, HotspotStroke);
                    }
                    if (isSel && _selectStroke.StrokeWidth > 0)
                    {
                        canvas.DrawRect(r, _selectStroke);
                    }

                    if (_labels && (_hotspots || isSel))
                    {
                        string text = o.ToString();
                        canvas.DrawText(text, r.Left + 4, r.Top + 13, SKTextAlign.Left, LabelFont, LabelShadow);
                        canvas.DrawText(text, r.Left + 3, r.Top + 12, SKTextAlign.Left, LabelFont, LabelPaint);
                    }
                }
            }

            if (_bounds && _size.Width > 0)
            {
                canvas.DrawRect(Snap(view.Map(new SKRect(0, 0, (float)_size.Width, (float)_size.Height))), BoundsStroke);
            }

            if (_movable != null)
            {
                DrawMoveTool(canvas, view);
            }
        }

        private static readonly SKPaint MoveStroke = new() { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
        private static readonly SKPaint MoveFill = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
        private static readonly SKPaint MoveFrameStroke = new() { Style = SKPaintStyle.Stroke, StrokeWidth = 1, PathEffect = SKPathEffect.CreateDash([4, 3], 0) };
        private static readonly SKColor MoveShadow = new(0, 0, 0, 160);

        /// <summary>
        /// The move tool on what it moves (a mod's object image, a mod cel in place): its frame dashed, and at its
        /// middle a square (move both ways) with an arrow along x and one along y; the handle under the pointer or
        /// dragged is lit, and while moving its readout (an image's top-left, how far a cel has gone) is by its corner.
        /// </summary>
        private void DrawMoveTool(SKCanvas canvas, in ViewTransform view)
        {
            var frame = Snap(view.Map(_movable.Rect));
            MoveFrameStroke.Color = _paints.MoveFrame;
            canvas.DrawRect(frame, MoveFrameStroke);

            var o = MoveOrigin(view, _movable.Rect);
            SKColor Colour(MoveHandle h, SKColor c) => _activeHandle == h ? _paints.MoveActive : c;
            void Arrow(float ux, float uy, SKColor colour)
            {
                var from = new SKPoint(o.X + ux * CentreHalf, o.Y + uy * CentreHalf);
                var to = new SKPoint(o.X + ux * ArrowLength, o.Y + uy * ArrowLength);
                using var head = new SKPath();
                head.MoveTo(to.X + ux * HeadLength, to.Y + uy * HeadLength);
                head.LineTo(to.X - uy * HeadHalf, to.Y + ux * HeadHalf);
                head.LineTo(to.X + uy * HeadHalf, to.Y - ux * HeadHalf);
                head.Close();
                MoveStroke.Color = MoveShadow;
                MoveStroke.StrokeWidth = 4;
                canvas.DrawLine(from, to, MoveStroke);
                canvas.DrawPath(head, MoveStroke);
                MoveStroke.Color = colour;
                MoveStroke.StrokeWidth = 2;
                canvas.DrawLine(from, to, MoveStroke);
                MoveFill.Color = colour;
                canvas.DrawPath(head, MoveFill);
            }
            Arrow(1, 0, Colour(MoveHandle.X, _paints.MoveX));
            Arrow(0, 1, Colour(MoveHandle.Y, _paints.MoveY));

            var square = new SKRect(o.X - CentreHalf, o.Y - CentreHalf, o.X + CentreHalf, o.Y + CentreHalf);
            MoveFill.Color = Colour(MoveHandle.Both, _paints.MoveBoth).WithAlpha(110);
            canvas.DrawRect(square, MoveFill);
            MoveStroke.Color = MoveShadow;
            MoveStroke.StrokeWidth = 3;
            canvas.DrawRect(square, MoveStroke);
            MoveStroke.Color = Colour(MoveHandle.Both, _paints.MoveBoth);
            MoveStroke.StrokeWidth = 1.5f;
            canvas.DrawRect(square, MoveStroke);

            if (_moving && _movable.Readout is { } text)
            {
                canvas.DrawText(text, frame.Left + 1, frame.Top - 4, SKTextAlign.Left, LabelFont, LabelShadow);
                canvas.DrawText(text, frame.Left, frame.Top - 5, SKTextAlign.Left, LabelFont, LabelPaint);
            }
        }

        /// <summary>Nearest-neighbour when magnifying (crisp pixels), mipmapped linear when minifying (no shimmer).</summary>
        internal static SKSamplingOptions PickSampling(SKCanvas canvas)
        {
            float scale = canvas.TotalMatrix.ScaleX;
            return scale >= 0.999f
                ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        }

        /// <summary>Align a 1px stroke rect to pixel centres.</summary>
        private static SKRect Snap(SKRect r) => new(
            MathF.Floor(r.Left) + 0.5f, MathF.Floor(r.Top) + 0.5f,
            MathF.Floor(r.Right) - 0.5f, MathF.Floor(r.Bottom) - 0.5f);
    }
}
