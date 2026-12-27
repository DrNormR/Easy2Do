using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Easy2Do.Models;
using Easy2Do.ViewModels;

namespace Easy2Do.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
    }

    // Drag to reorder: the card follows the pointer and the others slide out of its way.

    private const double DragThreshold = 5;
    private const double ScrollEdge = 40;

    private sealed class NoteDrag
    {
        public required Note Note;
        public required MainViewModel ViewModel;
        public required IPointer Pointer;
        public required double StartY;       // in the list, so scrolling is included
        public double PointerY;              // in the visible part of the list
        public bool Moving;
        public List<Control> Cards = new();
        public List<Rect> Places = new();    // where each card was when the drag began
        public int From;
        public int To;
    }

    private NoteDrag? _drag;
    private DispatcherTimer? _scrollTimer;

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // A finger on the card scrolls the list; the handle is there to drag with.
        if (e.Pointer.Type != PointerType.Touch)
            BeginDrag(sender, e);
    }

    private void OnHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.PreventGestureRecognition();
        BeginDrag(sender, e);
        e.Handled = true;
    }

    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_drag != null
            || (sender as Control)?.DataContext is not Note note
            || DataContext is not MainViewModel viewModel
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var pointerY = e.GetPosition(NotesScroll).Y;
        _drag = new NoteDrag
        {
            Note = note,
            ViewModel = viewModel,
            Pointer = e.Pointer,
            StartY = pointerY + NotesScroll.Offset.Y,
            PointerY = pointerY
        };
        viewModel.Notes.CollectionChanged += OnNotesChangedWhileDragging;
        e.Pointer.Capture(NotesList);
    }

    private void OnNotesPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(e.Pointer, drag.Pointer)) return;

        drag.PointerY = e.GetPosition(NotesScroll).Y;
        if (!drag.Moving)
        {
            if (Math.Abs(drag.PointerY + NotesScroll.Offset.Y - drag.StartY) < DragThreshold) return;
            if (!StartMoving(drag))
            {
                EndDrag(keep: false);
                return;
            }
        }
        UpdateDrag(drag);
    }

    private void OnNotesPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag is { } drag && ReferenceEquals(e.Pointer, drag.Pointer))
            EndDrag(keep: true);
    }

    private void OnNotesPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndDrag(keep: false);

    // A sync added or removed a note, so the cards are no longer where the drag thinks they are.
    private void OnNotesChangedWhileDragging(object? sender, NotifyCollectionChangedEventArgs e) => EndDrag(keep: false);

    private bool StartMoving(NoteDrag drag)
    {
        drag.From = drag.To = drag.ViewModel.Notes.IndexOf(drag.Note);
        for (var i = 0; i < drag.ViewModel.Notes.Count; i++)
        {
            if (NotesList.ContainerFromIndex(i) is not { } card) return false;
            drag.Cards.Add(card);
            drag.Places.Add(card.Bounds);
        }

        drag.Moving = true;
        for (var i = 0; i < drag.Cards.Count; i++)
        {
            if (i == drag.From) continue;
            drag.Cards[i].Transitions = new Transitions
            {
                new TransformOperationsTransition
                {
                    Property = RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(150)
                }
            };
        }
        drag.Cards[drag.From].ZIndex = 1;
        SetDraggingLook(drag, true);

        _scrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, OnScrollTick);
        _scrollTimer.Start();
        return true;
    }

    private void UpdateDrag(NoteDrag drag)
    {
        var place = drag.Places[drag.From];
        var offset = Math.Clamp(drag.PointerY + NotesScroll.Offset.Y - drag.StartY,
            drag.Places[0].Top - place.Top, drag.Places[^1].Bottom - place.Bottom);
        SetOffset(drag.Cards[drag.From], offset);

        // The others give way once the dragged card's leading edge passes their middle.
        var to = drag.From;
        while (to < drag.Cards.Count - 1 && place.Bottom + offset > drag.Places[to + 1].Center.Y) to++;
        while (to > 0 && place.Top + offset < drag.Places[to - 1].Center.Y) to--;
        if (to == drag.To) return;

        drag.To = to;
        for (var i = 0; i < drag.Cards.Count; i++)
        {
            if (i == drag.From) continue;
            SetOffset(drag.Cards[i],
                i > drag.From && i <= to ? -place.Height :
                i < drag.From && i >= to ? place.Height : 0);
        }
    }

    /// <summary>Scrolls while a card is held near the top or bottom edge.</summary>
    private void OnScrollTick(object? sender, EventArgs e)
    {
        if (_drag is not { Moving: true } drag) return;

        var intoBottom = drag.PointerY - (NotesScroll.Viewport.Height - ScrollEdge);
        var intoTop = ScrollEdge - drag.PointerY;
        var step = intoBottom > 0 ? Math.Min(intoBottom, ScrollEdge) / 4
            : intoTop > 0 ? -Math.Min(intoTop, ScrollEdge) / 4 : 0;
        if (step != 0)
        {
            var furthest = Math.Max(0, NotesScroll.Extent.Height - NotesScroll.Viewport.Height);
            NotesScroll.Offset = NotesScroll.Offset.WithY(Math.Clamp(NotesScroll.Offset.Y + step, 0, furthest));
        }
        UpdateDrag(drag); // the mouse wheel may have scrolled the list too
    }

    private void EndDrag(bool keep)
    {
        if (_drag is not { } drag) return;
        _drag = null;
        _scrollTimer?.Stop();
        _scrollTimer = null;
        drag.ViewModel.Notes.CollectionChanged -= OnNotesChangedWhileDragging;

        SetDraggingLook(drag, false);
        foreach (var card in drag.Cards)
        {
            card.Transitions = null; // the cards are already in place; don't animate them again
            card.RenderTransform = null;
            card.ZIndex = 0;
        }
        drag.Pointer.Capture(null);

        if (keep && drag.Moving)
            _ = drag.ViewModel.MoveNoteAsync(drag.Note, drag.To);
    }

    private static void SetDraggingLook(NoteDrag drag, bool on)
    {
        if (drag.Cards.ElementAtOrDefault(drag.From) is Avalonia.Controls.Presenters.ContentPresenter { Child: Border card })
            card.Classes.Set("dragging", on);
    }

    private static void SetOffset(Control card, double y) =>
        card.RenderTransform = TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"translateY({y:0.##}px)"));
}
