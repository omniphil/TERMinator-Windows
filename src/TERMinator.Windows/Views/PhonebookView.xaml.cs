using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using TERMinator.Windows.Controls;
using TERMinator.Windows.Models;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

public partial class PhonebookView : UserControl
{
    private Point _dragStartPoint;
    private SavedConnection? _draggedItem;
    private ListBoxItem? _draggedContainer;
    private DragAdorner? _dragAdorner;


    public PhonebookView()
    {
        InitializeComponent();
        Loaded += PhonebookView_Loaded;
    }

    private void PhonebookView_Loaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is PhonebookViewModel vm)
        {
            vm.PropertyChanged += ViewModel_PropertyChanged;
            ApplyViewMode(vm.ViewMode);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PhonebookViewModel.ViewMode) && sender is PhonebookViewModel vm)
            ApplyViewMode(vm.ViewMode);
    }

    private void ApplyViewMode(int mode)
    {
        var templateKey = mode switch
        {
            0 => "ListTemplate",
            2 => "LargeTileTemplate",
            3 => "SmallTileTemplate",
            _ => "MediumTileTemplate"
        };
        var panelKey = mode == 0 ? "ListPanel" : "TilePanel";
        var containerKey = mode == 0 ? "ListContainerStyle" : "TileContainerStyle";

        TileList.ItemTemplate = (DataTemplate)Resources[templateKey];
        TileList.ItemsPanel = (ItemsPanelTemplate)Resources[panelKey];
        TileList.ItemContainerStyle = (Style)Resources[containerKey];
    }

    private void TileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is PhonebookViewModel vm && vm.SelectedConnection != null)
        {
            vm.EditConnectionCommand.Execute(null);
        }
    }

    private void TileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _draggedContainer = FindListBoxItem(e.OriginalSource as DependencyObject);
        _draggedItem = _draggedContainer?.DataContext as SavedConnection;
    }

    private void TileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _draggedItem = null;
        _draggedContainer = null;
    }

    private void TileList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedItem == null || _draggedContainer == null)
            return;

        var pos = e.GetPosition(null);
        var diff = _dragStartPoint - pos;

        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            // Fade the source item
            _draggedContainer.Opacity = 0.3;

            // Create adorner
            var adornerLayer = AdornerLayer.GetAdornerLayer(TileList);
            if (adornerLayer != null)
            {
                var mousePos = e.GetPosition(TileList);
                _dragAdorner = new DragAdorner(TileList, _draggedContainer, mousePos);
                adornerLayer.Add(_dragAdorner);
            }

            var data = new DataObject(typeof(SavedConnection), _draggedItem);
            DragDrop.DoDragDrop(TileList, data, DragDropEffects.Move);

            // Clean up after drag ends (drop or cancel)
            RemoveDragAdorner();
            if (_draggedContainer != null)
                _draggedContainer.Opacity = 1.0;
            _draggedItem = null;
            _draggedContainer = null;
        }
    }

    private void TileList_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(SavedConnection)))
        {
            e.Effects = DragDropEffects.Move;
            // Update adorner position
            _dragAdorner?.UpdatePosition(e.GetPosition(TileList));
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void TileList_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not PhonebookViewModel vm) return;
        if (!e.Data.GetDataPresent(typeof(SavedConnection))) return;

        var dragged = (SavedConnection)e.Data.GetData(typeof(SavedConnection));
        var target = GetItemAtDragPoint(e);

        if (target == null || target.Id == dragged.Id) return;

        int targetIndex = -1;
        for (int i = 0; i < vm.Connections.Count; i++)
        {
            if (vm.Connections[i].Id == target.Id)
            {
                targetIndex = i;
                break;
            }
        }

        if (targetIndex >= 0)
            vm.MoveConnectionTo(dragged.Id, targetIndex);
    }

    private void RemoveDragAdorner()
    {
        if (_dragAdorner == null) return;
        var adornerLayer = AdornerLayer.GetAdornerLayer(TileList);
        adornerLayer?.Remove(_dragAdorner);
        _dragAdorner = null;
    }

    private ListBoxItem? FindListBoxItem(DependencyObject? element)
    {
        while (element != null)
        {
            if (element is ListBoxItem item)
                return item;
            element = VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private SavedConnection? GetItemAtDragPoint(DragEventArgs e)
    {
        var pos = e.GetPosition(TileList);
        var hit = VisualTreeHelper.HitTest(TileList, pos);
        if (hit?.VisualHit == null) return null;

        var item = FindListBoxItem(hit.VisualHit);
        return item?.DataContext as SavedConnection;
    }
}
