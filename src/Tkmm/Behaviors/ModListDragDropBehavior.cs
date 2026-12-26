using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Tkmm.Core;
using Tkmm.Core.Helpers;
using TkSharp.Core.Models;

namespace Tkmm.Behaviors;

public enum ModListDragDropMode
{
    None,
    ProfileReorder,
    ProfileCrossList,
    LibrarySource
}

public readonly record struct RowBoundsInfo(int Index, double TopY, double BottomY);

public readonly record struct DropTargetResult(int InsertIndex, double IndicatorY, bool IsNoOp);

/// <summary>
/// Native Avalonia 11.3 drag-and-drop reordering and cross-list transfer for mod ListBoxes.
/// Defers all collection mutations until Drop (Esc or outside drop cancels cleanly), draws a
/// crisp insertion-line adorner between rows, auto-scrolls near viewport edges, ignores clicks
/// on interactive row controls (checkboxes, buttons, toggles), and lets external file drops
/// bubble up to the window installer untouched.
/// </summary>
public static class ModListDragDropBehavior
{
    public const double DragThresholdPixels = 6.0;
    public const double AutoScrollEdgeMargin = 34.0;
    public const string DragSourcePseudoClass = "drag-source";

    public static readonly DataFormat<string> DragPayloadFormat =
        DataFormat.CreateStringApplicationFormat("tkmm-mod-drag");

    public static readonly AttachedProperty<ModListDragDropMode> ModeProperty =
        AvaloniaProperty.RegisterAttached<ListBox, ModListDragDropMode>(
            "Mode",
            typeof(ModListDragDropBehavior),
            ModListDragDropMode.None);

    private static readonly AttachedProperty<ModListDragDropController?> ControllerProperty =
        AvaloniaProperty.RegisterAttached<ListBox, ModListDragDropController?>(
            "Controller",
            typeof(ModListDragDropBehavior));

    private static readonly ConcurrentDictionary<string, ActiveDragSession> ActiveSessions = new();
    private static readonly object ControllersGate = new();
    private static readonly List<WeakReference<ModListDragDropController>> ActiveControllers = [];

    static ModListDragDropBehavior()
    {
        ModeProperty.Changed.AddClassHandler<ListBox>(OnModeChanged);
    }

    public static ModListDragDropMode GetMode(ListBox element) => element.GetValue(ModeProperty);

    public static void SetMode(ListBox element, ModListDragDropMode value) => element.SetValue(ModeProperty, value);

    internal static void DebugShowInsertionLine(ListBox listBox, double indicatorY)
    {
        listBox.GetValue(ControllerProperty)?.ShowInsertionLineForTest(indicatorY);
    }

    internal static void DebugShowTargetOutline(ListBox listBox)
    {
        listBox.GetValue(ControllerProperty)?.ShowOutlineForTest();
    }

    private static void OnModeChanged(ListBox listBox, AvaloniaPropertyChangedEventArgs e)
    {
        var oldController = listBox.GetValue(ControllerProperty);
        if (oldController is not null) {
            oldController.Detach();
            listBox.SetValue(ControllerProperty, null);
        }

        if (e.NewValue is ModListDragDropMode mode && mode != ModListDragDropMode.None) {
            var controller = new ModListDragDropController(listBox, mode);
            listBox.SetValue(ControllerProperty, controller);
            controller.Attach();
        }
    }

    /// <summary>
    /// Computes the exact insertion index and Y coordinate for the drop indicator line.
    /// Pure helper for deterministic behavior and automated testing.
    /// </summary>
    public static DropTargetResult ComputeDropTarget(
        IReadOnlyList<RowBoundsInfo> rows,
        double pointerY,
        double viewportHeight,
        int totalItemCount,
        int sourceIndexInSameList)
    {
        int insertIndex;
        double indicatorY;

        if (rows.Count == 0 || totalItemCount <= 0) {
            insertIndex = 0;
            indicatorY = 4.0;
        }
        else {
            var sorted = rows.Count <= 1 ? rows : rows.OrderBy(static r => r.TopY).ToList();
            var first = sorted[0];
            var last = sorted[^1];

            if (pointerY <= first.TopY) {
                insertIndex = Math.Clamp(first.Index, 0, totalItemCount);
                indicatorY = first.TopY;
            }
            else if (pointerY >= last.BottomY) {
                insertIndex = Math.Clamp(last.Index + 1, 0, totalItemCount);
                indicatorY = last.BottomY;
            }
            else {
                insertIndex = Math.Clamp(last.Index + 1, 0, totalItemCount);
                indicatorY = last.BottomY;

                for (int i = 0; i < sorted.Count; i++) {
                    var row = sorted[i];
                    if (pointerY < row.TopY) {
                        // Pointer sits in the gap between row i-1 and row i.
                        insertIndex = Math.Clamp(row.Index, 0, totalItemCount);
                        indicatorY = i > 0
                            ? (sorted[i - 1].BottomY + row.TopY) / 2.0
                            : row.TopY;
                        break;
                    }

                    if (pointerY <= row.BottomY) {
                        double mid = (row.TopY + row.BottomY) / 2.0;
                        if (pointerY < mid) {
                            insertIndex = Math.Clamp(row.Index, 0, totalItemCount);
                            indicatorY = row.TopY;
                        }
                        else {
                            insertIndex = Math.Clamp(row.Index + 1, 0, totalItemCount);
                            indicatorY = row.BottomY;
                        }
                        break;
                    }
                }
            }
        }

        double maxY = Math.Max(2.0, viewportHeight - 2.0);
        indicatorY = Math.Clamp(indicatorY, 2.0, maxY);

        bool isNoOp = sourceIndexInSameList >= 0
            && (insertIndex == sourceIndexInSameList || insertIndex == sourceIndexInSameList + 1);

        return new DropTargetResult(insertIndex, indicatorY, isNoOp);
    }

    /// <summary>
    /// Converts an insertion-slot index (0..Count) into the destination index for
    /// <see cref="ObservableCollection{T}.Move"/>.
    /// </summary>
    public static int ComputeMoveDestinationIndex(int sourceIndex, int insertIndex)
    {
        return insertIndex > sourceIndex ? insertIndex - 1 : insertIndex;
    }

    /// <summary>
    /// Returns true if the pointer press originated inside an interactive control (checkbox,
    /// Options toggle, dot/warning/update buttons, scrollbar, etc.) that must not initiate drag.
    /// </summary>
    public static bool ShouldIgnoreDragSource(Visual? hitVisual, Visual stopAt)
    {
        Visual? current = hitVisual;
        while (current is not null && !ReferenceEquals(current, stopAt)) {
            if (current is Button
                or ToggleButton
                or CheckBox
                or ScrollBar
                or Thumb
                or TextBox
                or MenuItem
                or ComboBox
                or Slider) {
                return true;
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    private static void RegisterController(ModListDragDropController controller)
    {
        lock (ControllersGate) {
            ActiveControllers.RemoveAll(static wr => !wr.TryGetTarget(out _));
            ActiveControllers.Add(new WeakReference<ModListDragDropController>(controller));
        }
    }

    private static void UnregisterController(ModListDragDropController controller)
    {
        lock (ControllersGate) {
            ActiveControllers.RemoveAll(wr => !wr.TryGetTarget(out var target) || ReferenceEquals(target, controller));
        }
    }

    private static void ClearAllVisualFeedback()
    {
        List<ModListDragDropController> snapshot = [];
        lock (ControllersGate) {
            ActiveControllers.RemoveAll(static wr => !wr.TryGetTarget(out _));
            foreach (var wr in ActiveControllers) {
                if (wr.TryGetTarget(out var c)) {
                    snapshot.Add(c);
                }
            }
        }

        foreach (var controller in snapshot) {
            controller.ClearFeedback();
        }
    }

    private sealed record ActiveDragSession(
        string Token,
        ListBox SourceListBox,
        ModListDragDropMode SourceMode,
        object Payload);

    private sealed class ModListDragDropController
    {
        private readonly ListBox _listBox;
        private readonly ModListDragDropMode _mode;
        private DropInsertionAdorner? _adorner;
        private Panel? _overlayHostPanel;

        private ListBoxItem? _pressedItem;
        private object? _pressedPayload;
        private PointerPressedEventArgs? _pressTriggerEvent;
        private object? _activeDragPayload;
        private Point _pressStartPoint;
        private bool _isDragging;

        private DispatcherTimer? _autoScrollTimer;
        private double _autoScrollDelta;

        public ModListDragDropController(ListBox listBox, ModListDragDropMode mode)
        {
            _listBox = listBox;
            _mode = mode;
        }

        public void Attach()
        {
            RegisterController(this);
            DragDrop.SetAllowDrop(_listBox, true);

            _listBox.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            _listBox.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
            _listBox.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
            _listBox.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Tunnel);

            _listBox.AddHandler(DragDrop.DragEnterEvent, OnDragOver);
            _listBox.AddHandler(DragDrop.DragOverEvent, OnDragOver);
            _listBox.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            _listBox.AddHandler(DragDrop.DropEvent, OnDrop);

            _listBox.ContainerPrepared += OnContainerPrepared;
            _listBox.ContainerClearing += OnContainerClearing;
            _listBox.DetachedFromVisualTree += OnDetachedFromVisualTree;
        }

        public void Detach()
        {
            ClearFeedback();
            ClearPendingPress();
            ClearDragSourceClasses();
            DetachAdorner();

            _listBox.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            _listBox.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
            _listBox.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
            _listBox.RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);

            _listBox.RemoveHandler(DragDrop.DragEnterEvent, OnDragOver);
            _listBox.RemoveHandler(DragDrop.DragOverEvent, OnDragOver);
            _listBox.RemoveHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            _listBox.RemoveHandler(DragDrop.DropEvent, OnDrop);

            _listBox.ContainerPrepared -= OnContainerPrepared;
            _listBox.ContainerClearing -= OnContainerClearing;
            _listBox.DetachedFromVisualTree -= OnDetachedFromVisualTree;
            UnregisterController(this);
        }

        private void OnContainerPrepared(object? sender, ContainerPreparedEventArgs e)
        {
            if (e.Container is not ListBoxItem item) {
                return;
            }

            if (_activeDragPayload is not null && ReferenceEquals(item.DataContext, _activeDragPayload)) {
                item.Classes.Add(DragSourcePseudoClass);
            }
            else {
                item.Classes.Remove(DragSourcePseudoClass);
            }
        }

        private void OnContainerClearing(object? sender, ContainerClearingEventArgs e)
        {
            if (e.Container is ListBoxItem item) {
                item.Classes.Remove(DragSourcePseudoClass);
            }
        }

        private void ClearDragSourceClasses()
        {
            foreach (var container in _listBox.GetRealizedContainers()) {
                if (container is ListBoxItem item) {
                    item.Classes.Remove(DragSourcePseudoClass);
                }
            }
        }

        private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            // Never remove sibling children from _overlayHostPanel during VisualTree detachment,
            // as Avalonia is actively iterating the parent's Children list.
            ClearFeedback();
            ClearPendingPress();
            _activeDragPayload = null;
            ClearDragSourceClasses();
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            ClearPendingPress();
            if (_isDragging) {
                return;
            }

            if (!e.GetCurrentPoint(_listBox).Properties.IsLeftButtonPressed) {
                return;
            }

            if (e.Source is not Visual sourceVisual) {
                return;
            }

            var item = FindListBoxItem(sourceVisual);
            if (item is null || ShouldIgnoreDragSource(sourceVisual, item)) {
                return;
            }

            var payload = item.DataContext;
            if (!IsDraggablePayload(payload)) {
                return;
            }

            _pressedItem = item;
            _pressedPayload = payload;
            _pressTriggerEvent = e;
            _pressStartPoint = e.GetPosition(_listBox);
        }

        private async void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (_isDragging || _pressedItem is null || _pressedPayload is null) {
                return;
            }

            if (!e.GetCurrentPoint(_listBox).Properties.IsLeftButtonPressed) {
                ClearPendingPress();
                return;
            }

            var currentPoint = e.GetPosition(_listBox);
            var dx = currentPoint.X - _pressStartPoint.X;
            var dy = currentPoint.Y - _pressStartPoint.Y;
            if ((dx * dx) + (dy * dy) < DragThresholdPixels * DragThresholdPixels) {
                return;
            }

            var dragItem = _pressedItem;
            var payload = _pressedPayload;
            PointerEventArgs triggerEvent = _pressTriggerEvent is not null ? _pressTriggerEvent : e;
            ClearPendingPress();

            _isDragging = true;
            _activeDragPayload = payload;
            var token = Guid.NewGuid().ToString("N");
            ActiveSessions[token] = new ActiveDragSession(token, _listBox, _mode, payload);
            dragItem.Classes.Add(DragSourcePseudoClass);

            try {
                var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.Create(DragPayloadFormat, token));
                await DragDrop.DoDragDropAsync(triggerEvent, transfer, DragDropEffects.Move);
            }
            catch {
                // Drag cancellation or platform rejection leaves the stack untouched.
            }
            finally {
                _activeDragPayload = null;
                dragItem.Classes.Remove(DragSourcePseudoClass);
                ClearDragSourceClasses();
                ActiveSessions.TryRemove(token, out _);
                ClearAllVisualFeedback();
                _isDragging = false;
            }
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            ClearPendingPress();
        }

        private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            ClearPendingPress();
        }

        private void ClearPendingPress()
        {
            _pressedItem = null;
            _pressedPayload = null;
            _pressTriggerEvent = null;
        }

        private bool IsDraggablePayload(object? payload) => _mode switch {
            ModListDragDropMode.ProfileReorder or ModListDragDropMode.ProfileCrossList => payload is TkProfileMod,
            ModListDragDropMode.LibrarySource => payload is TkMod,
            _ => false
        };

        private void OnDragOver(object? sender, DragEventArgs e)
        {
            if (!TryGetSession(e, out var session)) {
                // External file/text drag: do not handle so ShellView's InstallModDropHandler receives it.
                return;
            }

            e.Handled = true;

            if (_mode == ModListDragDropMode.LibrarySource) {
                if (session.Payload is TkProfileMod) {
                    e.DragEffects = DragDropEffects.Move;
                    ShowWholeTargetHighlight();
                }
                else {
                    // Reject intra-list shuffling on the alphabetically sorted library list.
                    e.DragEffects = DragDropEffects.None;
                    ClearFeedback();
                }
                return;
            }

            // ProfileReorder or ProfileCrossList target
            if (!CanDropIntoProfileList(session, out int sourceIndexInSameList, out int totalCount)) {
                e.DragEffects = DragDropEffects.None;
                ClearFeedback();
                return;
            }

            var pointerPos = e.GetPosition(_listBox);
            var rows = CollectRealizedRowBounds();
            var result = ComputeDropTarget(rows, pointerPos.Y, _listBox.Bounds.Height, totalCount, sourceIndexInSameList);

            e.DragEffects = DragDropEffects.Move;
            if (result.IsNoOp) {
                HideAdorner();
            }
            else {
                ShowInsertionLine(result.IndicatorY);
            }

            UpdateAutoScroll(pointerPos.Y);
        }

        private void OnDragLeave(object? sender, DragEventArgs e)
        {
            ClearFeedback();
        }

        private void OnDrop(object? sender, DragEventArgs e)
        {
            if (!TryGetSession(e, out var session)) {
                // External file/text drop: bubble to window install handler.
                return;
            }

            e.Handled = true;
            ClearFeedback();

            if (_mode == ModListDragDropMode.LibrarySource) {
                if (session.Payload is TkProfileMod profileModToRemove) {
                    TKMM.ModManager.GetCurrentProfile().Mods.Remove(profileModToRemove);
                    e.DragEffects = DragDropEffects.Move;
                }
                else {
                    e.DragEffects = DragDropEffects.None;
                }
                return;
            }

            if (!CanDropIntoProfileList(session, out int sourceIndexInSameList, out int totalCount)) {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            var pointerPos = e.GetPosition(_listBox);
            var rows = CollectRealizedRowBounds();
            var result = ComputeDropTarget(rows, pointerPos.Y, _listBox.Bounds.Height, totalCount, sourceIndexInSameList);

            var profile = ResolveTargetProfile();
            if (profile is null) {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            if (session.Payload is TkProfileMod draggedProfileMod) {
                if (result.IsNoOp || sourceIndexInSameList < 0) {
                    e.DragEffects = DragDropEffects.None;
                    return;
                }

                int destIndex = ComputeMoveDestinationIndex(sourceIndexInSameList, result.InsertIndex);
                ProfileModOrderHelper.MoveTo(profile, draggedProfileMod, destIndex);
                e.DragEffects = DragDropEffects.Move;
                return;
            }

            if (session.Payload is TkMod draggedLibraryMod && _mode == ModListDragDropMode.ProfileCrossList) {
                if (result.IsNoOp) {
                    e.DragEffects = DragDropEffects.None;
                    return;
                }

                ProfileModOrderHelper.InsertModAt(profile, draggedLibraryMod.GetProfileMod(), result.InsertIndex);
                e.DragEffects = DragDropEffects.Move;
            }
        }

        private bool CanDropIntoProfileList(ActiveDragSession session, out int sourceIndexInSameList, out int totalCount)
        {
            sourceIndexInSameList = -1;
            totalCount = 0;

            if (_listBox.ItemsSource is not ObservableCollection<TkProfileMod> mods) {
                return false;
            }

            totalCount = mods.Count;

            if (session.Payload is TkProfileMod profileMod) {
                if (!ReferenceEquals(session.SourceListBox, _listBox)) {
                    return false;
                }

                sourceIndexInSameList = mods.IndexOf(profileMod);
                return sourceIndexInSameList >= 0;
            }

            if (session.Payload is TkMod mod && _mode == ModListDragDropMode.ProfileCrossList) {
                for (int i = 0; i < mods.Count; i++) {
                    if (mods[i].Mod.Id == mod.Id) {
                        sourceIndexInSameList = i;
                        break;
                    }
                }
                return true;
            }

            return false;
        }

        private TkProfile? ResolveTargetProfile()
        {
            var current = TKMM.ModManager.CurrentProfile;
            if (current is not null && ReferenceEquals(current.Mods, _listBox.ItemsSource)) {
                return current;
            }

            foreach (var p in TKMM.ModManager.Profiles) {
                if (ReferenceEquals(p.Mods, _listBox.ItemsSource)) {
                    return p;
                }
            }

            return current;
        }

        private List<RowBoundsInfo> CollectRealizedRowBounds()
        {
            List<RowBoundsInfo> rows = [];
            foreach (var container in _listBox.GetRealizedContainers()) {
                if (container is not ListBoxItem item || item.Bounds.Height <= 0) {
                    continue;
                }

                int index = _listBox.IndexFromContainer(item);
                if (index < 0) {
                    continue;
                }

                var topLeft = item.TranslatePoint(new Point(0, 0), _listBox);
                if (topLeft is null) {
                    continue;
                }

                rows.Add(new RowBoundsInfo(index, topLeft.Value.Y, topLeft.Value.Y + item.Bounds.Height));
            }
            return rows;
        }

        private ListBoxItem? FindListBoxItem(Visual start)
        {
            Visual? current = start;
            while (current is not null && !ReferenceEquals(current, _listBox)) {
                if (current is ListBoxItem item) {
                    return item;
                }
                current = current.GetVisualParent();
            }
            return null;
        }

        private static bool TryGetSession(DragEventArgs e, out ActiveDragSession session)
        {
            session = null!;
            if (e.DataTransfer.TryGetValue(DragPayloadFormat) is not { Length: > 0 } token) {
                return false;
            }

            return ActiveSessions.TryGetValue(token, out session!);
        }

        private void EnsureAdornerAttached()
        {
            if (_listBox.Parent is not Panel hostPanel) {
                return;
            }

            if (_adorner is not null && ReferenceEquals(_overlayHostPanel, hostPanel)) {
                SyncOverlayLayout(_adorner, _listBox);
                return;
            }

            DetachAdorner();

            _adorner = new DropInsertionAdorner(_listBox) {
                IsHitTestVisible = false,
                ClipToBounds = true,
                ZIndex = 100,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
            };
            SyncOverlayLayout(_adorner, _listBox);
            _overlayHostPanel = hostPanel;
            hostPanel.Children.Add(_adorner);
        }

        private static void SyncOverlayLayout(Control overlay, Control target)
        {
            Grid.SetRow(overlay, Grid.GetRow(target));
            Grid.SetColumn(overlay, Grid.GetColumn(target));
            Grid.SetRowSpan(overlay, Grid.GetRowSpan(target));
            Grid.SetColumnSpan(overlay, Grid.GetColumnSpan(target));
            overlay.Margin = target.Margin;
        }

        private void DetachAdorner()
        {
            if (_adorner is not null && _overlayHostPanel is not null) {
                _overlayHostPanel.Children.Remove(_adorner);
            }
            _adorner = null;
            _overlayHostPanel = null;
        }

        private void ShowInsertionLine(double indicatorY)
        {
            EnsureAdornerAttached();
            if (_adorner is null) {
                return;
            }

            double rightInset = GetVerticalScrollBarInset();
            _adorner.ShowLine(indicatorY, rightInset);
        }

        private void ShowWholeTargetHighlight()
        {
            EnsureAdornerAttached();
            _adorner?.ShowOutline();
        }

        private void HideAdorner()
        {
            _adorner?.Hide();
        }

        private double GetVerticalScrollBarInset()
        {
            var sv = _listBox.FindDescendantOfType<ScrollViewer>();
            if (sv is not null && sv.Extent.Height > sv.Viewport.Height + 0.5) {
                return 16.0;
            }
            return 6.0;
        }

        private void UpdateAutoScroll(double pointerY)
        {
            var sv = _listBox.FindDescendantOfType<ScrollViewer>();
            if (sv is null || sv.Extent.Height <= sv.Viewport.Height + 0.5) {
                StopAutoScroll();
                return;
            }

            double height = _listBox.Bounds.Height;
            if (height <= AutoScrollEdgeMargin * 2) {
                StopAutoScroll();
                return;
            }

            double delta = 0;
            if (pointerY < AutoScrollEdgeMargin) {
                double factor = Math.Clamp((AutoScrollEdgeMargin - pointerY) / AutoScrollEdgeMargin, 0.15, 1.0);
                delta = -(2.0 + (8.0 * factor));
            }
            else if (pointerY > height - AutoScrollEdgeMargin) {
                double factor = Math.Clamp((pointerY - (height - AutoScrollEdgeMargin)) / AutoScrollEdgeMargin, 0.15, 1.0);
                delta = 2.0 + (8.0 * factor);
            }

            if (Math.Abs(delta) < 0.01) {
                StopAutoScroll();
                return;
            }

            _autoScrollDelta = delta;
            if (_autoScrollTimer is null) {
                _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                _autoScrollTimer.Tick += OnAutoScrollTick;
            }
            if (!_autoScrollTimer.IsEnabled) {
                _autoScrollTimer.Start();
            }
        }

        private void OnAutoScrollTick(object? sender, EventArgs e)
        {
            var sv = _listBox.FindDescendantOfType<ScrollViewer>();
            if (sv is null) {
                StopAutoScroll();
                return;
            }

            double maxOffset = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
            double nextY = Math.Clamp(sv.Offset.Y + _autoScrollDelta, 0, maxOffset);
            if (Math.Abs(nextY - sv.Offset.Y) < 0.01) {
                StopAutoScroll();
                return;
            }

            sv.Offset = new Vector(sv.Offset.X, nextY);
        }

        private void StopAutoScroll()
        {
            _autoScrollDelta = 0;
            _autoScrollTimer?.Stop();
        }

        public void ClearFeedback()
        {
            StopAutoScroll();
            HideAdorner();
        }

        public void ShowInsertionLineForTest(double indicatorY) => ShowInsertionLine(indicatorY);

        public void ShowOutlineForTest() => ShowWholeTargetHighlight();
    }

    /// <summary>
    /// Non-hit-testable adorner rendered above the mod ListBox showing either a crisp horizontal
    /// insertion line (between rows) or a subtle target outline (remove-from-profile drop).
    /// </summary>
    public sealed class DropInsertionAdorner : Control
    {
        private readonly ListBox _listBox;
        private bool _showLine;
        private bool _showOutline;
        private double _lineY;
        private double _rightInset = 6.0;

        public DropInsertionAdorner(ListBox listBox)
        {
            _listBox = listBox;
            IsHitTestVisible = false;
        }

        public void ShowLine(double y, double rightInset)
        {
            bool changed = !_showLine || _showOutline || Math.Abs(_lineY - y) > 0.5 || Math.Abs(_rightInset - rightInset) > 0.5;
            _showLine = true;
            _showOutline = false;
            _lineY = y;
            _rightInset = rightInset;
            if (changed) {
                InvalidateVisual();
            }
        }

        public void ShowOutline()
        {
            bool changed = !_showOutline || _showLine;
            _showLine = false;
            _showOutline = true;
            if (changed) {
                InvalidateVisual();
            }
        }

        public void Hide()
        {
            if (!_showLine && !_showOutline) {
                return;
            }
            _showLine = false;
            _showOutline = false;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (!_showLine && !_showOutline) {
                return;
            }

            var accentColor = ResolveAccentColor();
            var accentBrush = new SolidColorBrush(accentColor);

            if (_showOutline) {
                var fillBrush = new SolidColorBrush(Color.FromArgb(24, accentColor.R, accentColor.G, accentColor.B));
                var pen = new Pen(accentBrush, 2.0);
                var rect = new Rect(1, 1, Math.Max(0, Bounds.Width - 2), Math.Max(0, Bounds.Height - 2));
                context.DrawRectangle(fillBrush, pen, rect, 6.0, 6.0);
                return;
            }

            double left = 6.0;
            double right = Math.Max(left + 12.0, Bounds.Width - _rightInset);
            double y = Math.Clamp(_lineY, 3.0, Math.Max(3.0, Bounds.Height - 3.0));

            // Crisp 2.5 px accent bar with subtle 3.5 px end caps (visible in both Dark and Light themes)
            var barRect = new Rect(left + 3.0, y - 1.25, Math.Max(4.0, (right - left) - 6.0), 2.5);
            context.DrawRectangle(accentBrush, null, barRect, 1.25, 1.25);
            context.DrawEllipse(accentBrush, null, new Point(left + 3.0, y), 3.5, 3.5);
            context.DrawEllipse(accentBrush, null, new Point(right - 3.0, y), 3.5, 3.5);
        }

        private Color ResolveAccentColor()
        {
            if (_listBox.TryFindResource("SystemAccentColor", _listBox.ActualThemeVariant, out var res)) {
                if (res is Color c) {
                    return c;
                }
                if (res is SolidColorBrush b) {
                    return b.Color;
                }
            }

            return Color.FromRgb(0x38, 0x98, 0xFF);
        }
    }
}
