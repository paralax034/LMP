// This source file is adapted from the WinUI project.
// (https://github.com/microsoft/microsoft-ui-xaml)
//
// Licensed to The Avalonia Project under MIT License, courtesy of The .NET Foundation.

using System.Collections.Specialized;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Avalonia.Controls
{
    internal sealed class ViewManager
    {
        private const int FirstRealizedElementIndexDefault = int.MaxValue;
        private const int LastRealizedElementIndexDefault = int.MinValue;

        private readonly ItemsRepeater _owner;
        private readonly List<PinnedElementInfo> _pinnedPool = new List<PinnedElementInfo>();
        private readonly UniqueIdElementPool _resetPool;
        private Control? _lastFocusedElement;
        private object? _pendingFocusSource;
        private int _focusTransferRevision;
        private bool _isDataSourceStableResetPending;
        private ElementFactoryGetArgs? _elementFactoryGetArgs;
        private ElementFactoryRecycleArgs? _elementFactoryRecycleArgs;
        private int _firstRealizedElementIndexHeldByLayout = FirstRealizedElementIndexDefault;
        private int _lastRealizedElementIndexHeldByLayout = LastRealizedElementIndexDefault;
        private bool _eventsSubscribed;

        public ViewManager(ItemsRepeater owner)
        {
            _owner = owner;
            _resetPool = new UniqueIdElementPool(owner);
        }

        public Control GetElement(int index, bool forceCreate, bool suppressAutoRecycle)
        {
            var element = forceCreate ? null : GetElementIfAlreadyHeldByLayout(index);
            if (element == null)
            {
                // check if this is the anchor made through repeater in preparation 
                // for a bring into view.
                var madeAnchor = _owner.MadeAnchor;
                if (madeAnchor != null)
                {
                    var anchorVirtInfo = ItemsRepeater.TryGetVirtualizationInfo(madeAnchor);
                    if (anchorVirtInfo!.Index == index)
                    {
                        element = madeAnchor;
                    }
                }
            }
            if (element == null) { element = GetElementFromUniqueIdResetPool(index); }
            if (element == null) { element = GetElementFromPinnedElements(index); }
            if (element == null) { element = GetElementFromElementFactory(index); }

            var virtInfo = ItemsRepeater.TryGetVirtualizationInfo(element);
            if (suppressAutoRecycle)
            {
                virtInfo!.AutoRecycleCandidate = false;
                Logger.TryGet(LogEventLevel.Verbose, "Repeater")?.Log(this, "GetElement: {Index} Not AutoRecycleCandidate:", virtInfo.Index);
            }
            else
            {
                virtInfo!.AutoRecycleCandidate = true;
                virtInfo.KeepAlive = true;
                Logger.TryGet(LogEventLevel.Verbose, "Repeater")?.Log(this, "GetElement: {Index} AutoRecycleCandidate:", virtInfo.Index);
            }

            return element;
        }

        public void ClearElement(Control element, bool isClearedDueToCollectionChange)
        {
            var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
            var index = virtInfo.Index;
            bool cleared =
                ClearElementToUniqueIdResetPool(element, virtInfo) ||
                ClearElementToPinnedPool(element, virtInfo, isClearedDueToCollectionChange);

            if (!cleared)
            {
                ClearElementToElementFactory(element);
            }

            // Both First and Last indices need to be valid or default.
            if (index == _firstRealizedElementIndexHeldByLayout && index == _lastRealizedElementIndexHeldByLayout)
            {
                // First and last were pointing to the same element and that is going away.
                InvalidateRealizedIndicesHeldByLayout();
            }
            else if (index == _firstRealizedElementIndexHeldByLayout)
            {
                // The FirstElement is going away, shrink the range by one.
                ++_firstRealizedElementIndexHeldByLayout;
            }
            else if (index == _lastRealizedElementIndexHeldByLayout)
            {
                // Last element is going away, shrink the range by one at the end.
                --_lastRealizedElementIndexHeldByLayout;
            }
            else
            {
                // Index is either outside the range we are keeping track of or inside the range.
                // In both these cases, we just keep the range we have. If this clear was due to 
                // a collection change, then in the CollectionChanged event, we will invalidate these guys.
            }
        }

        public void ClearElementToElementFactory(Control element)
        {
            var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
            int clearedIndex = virtInfo.Index;
            // Focus ownership and the logical index must be captured before recycling;
            // MoveOwnershipToElementFactory clears both the index and pin count.
            var root = element.IsKeyboardFocusWithin || ReferenceEquals(_lastFocusedElement, element)
                ? TopLevel.GetTopLevel(_owner) : null;
            bool hadFocus = IsFocusWithin(element, root?.FocusManager?.GetFocusedElement() as Visual);

            _owner.OnElementClearing(element);

            // ElementClearing observers can move focus (e.g. closing a popup). Respect that.
            var focusBeforeRecycle = root?.FocusManager?.GetFocusedElement();
            bool transferFocus = hadFocus && CanTransferFocus(root) &&
                IsFocusWithin(element, focusBeforeRecycle as Visual);
            bool reconcileFocus = transferFocus || ReferenceEquals(_lastFocusedElement, element);
            if (ReferenceEquals(_lastFocusedElement, element))
                SetFocusedElement(null); // release the focus pin while the row is still realized

            virtInfo.MoveOwnershipToElementFactory();

            // Explicitly set null (NOT ClearValue!) so the container in ItemsRepeater.Children
            // does not inherit the DataContext of the parent page (HomeViewModel / TestRunnerViewModel)
            // and simultaneously releases the reference to the evicted TrackItemViewModel.
            if (virtInfo.MustClearDataContext)
            {
                element.SetCurrentValue(StyledElement.DataContextProperty, null);
                virtInfo.MustClearDataContext = false;
            }

            if (_owner.ItemTemplateShim != null)
            {
                var context = _elementFactoryRecycleArgs ??= new ElementFactoryRecycleArgs();
                context.Element = element;
                context.Parent = _owner;

                _owner.ItemTemplateShim.RecycleElement(context);

                context.Element = null;
                context.Parent = null;
            }
            else
            {
                if (!_owner.Children.Remove(element))
                {
                    throw new InvalidOperationException("ItemsRepeater's child not found in its Children collection.");
                }
            }

            if (transferFocus && clearedIndex >= 0 && focusBeforeRecycle != null &&
                MayRestoreFocus(root, focusBeforeRecycle))
                ScheduleFocusTransfer(root!, clearedIndex, focusBeforeRecycle);

            if (reconcileFocus)
                UpdateFocusedElement();
        }

        private static bool IsFocusWithin(Control element, Visual? focused)
        {
            for (var current = focused; current != null; current = current.GetVisualParent())
            {
                if (ReferenceEquals(current, element)) return true;
            }
            return false;
        }

        private bool CanTransferFocus(TopLevel? root)
        {
            if (root == null || !ReferenceEquals(TopLevel.GetTopLevel(_owner), root) ||
                !_owner.IsEffectivelyVisible || !_owner.IsEffectivelyEnabled ||
                root is Window { WindowState: WindowState.Minimized }) return false;

            // Persistent pages remain mounted when inactive. Their input-disabled
            // ancestor must not regain focus as a side effect of a background reset.
            for (Visual? visual = _owner; visual != null; visual = visual.GetVisualParent())
            {
                if (visual is Avalonia.Input.InputElement { IsHitTestVisible: false }) return false;
            }
            return true;
        }

        private bool MayRestoreFocus(TopLevel? root, object expectedFocus)
        {
            if (!CanTransferFocus(root)) return false;
            var focused = root!.FocusManager?.GetFocusedElement();
            return focused == null || ReferenceEquals(focused, expectedFocus);
        }

        private void ScheduleFocusTransfer(TopLevel root, int clearedIndex, object expectedFocus)
        {
            // A collection change can clear the entire layout range. Transferring immediately
            // would focus another row that is about to be recycled, cascading through the list.
            // Retain the original logical index and wait for the surviving rows to be laid out.
            if (ReferenceEquals(_pendingFocusSource, expectedFocus)) return;
            _pendingFocusSource = expectedFocus;
            int revision = ++_focusTransferRevision;
            Dispatcher.UIThread.Post(() =>
            {
                if (revision != _focusTransferRevision) return;
                _pendingFocusSource = null;
                if (!MayRestoreFocus(root, expectedFocus)) return;

                var (next, previous) = FindFocusCandidates(clearedIndex);
                if (next?.Focus() != true && MayRestoreFocus(root, expectedFocus))
                    previous?.Focus();

                // Focus() can fail or synchronously raise GotFocus/LostFocus. This same
                // reconciliation path owns the pin; never manually pin a candidate twice.
                UpdateFocusedElement();
            }, DispatcherPriority.Loaded);
        }

        internal (Control? Next, Control? Previous) FindFocusCandidates(int clearedIndex)
        {
            // The next element can have the same index after a deletion. If there is no
            // focusable next row, fall back to the nearest surviving previous row.
            if (clearedIndex < 0) return default;

            int previousIndex = int.MinValue;
            int nextIndex = int.MaxValue;
            Control? next = null;
            Control? previous = null;

            foreach (var child in _owner.Children)
            {
                var info = ItemsRepeater.TryGetVirtualizationInfo(child);
                if (info?.IsHeldByLayout != true) continue;
                int index = info.Index;
                if (index >= clearedIndex && index < nextIndex)
                {
                    var candidate = FindFocusableControl(child);
                    if (candidate == null) continue;
                    next = candidate;
                    nextIndex = index;
                }
                else if (index < clearedIndex && index > previousIndex)
                {
                    var candidate = FindFocusableControl(child);
                    if (candidate == null) continue;
                    previous = candidate;
                    previousIndex = index;
                }
            }
            return (next, previous);
        }

        private static Control? FindFocusableControl(Control element)
        {
            static bool CanFocus(Control control) =>
                control.Focusable && control.IsEffectivelyVisible && control.IsEffectivelyEnabled;

            if (CanFocus(element)) return element;
            foreach (var child in element.GetVisualDescendants())
            {
                if (child is Control control && CanFocus(control)) return control;
            }
            return null;
        }

        public int GetElementIndex(VirtualizationInfo? virtInfo)
        {
            if (virtInfo == null)
            {
                //Element is not a child of this ItemsRepeater.
                return -1;
            }

            return virtInfo.IsRealized || virtInfo.IsInUniqueIdResetPool ? virtInfo.Index : -1;
        }

        public void PrunePinnedElements()
        {
            EnsureEventSubscriptions();

            // Go through pinned elements and make sure they still have
            // a reason to be pinned.
            for (var i = 0; i < _pinnedPool.Count; ++i)
            {
                var elementInfo = _pinnedPool[i];
                var virtInfo = elementInfo.VirtualizationInfo;

                if (!virtInfo.IsPinned)
                {
                    _pinnedPool.RemoveAt(i);
                    --i;

                    // Pinning was the only thing keeping this element alive.
                    ClearElementToElementFactory(elementInfo.PinnedElement);
                }
            }
        }

        public void UpdatePin(Control element, bool addPin)
        {
            var parent = element.GetVisualParent();
            var child = (Visual)element;

            while (parent != null)
            {
                if (parent is ItemsRepeater repeater)
                {
                    var virtInfo = ItemsRepeater.GetVirtualizationInfo((Control)child);
                    if (virtInfo.IsRealized)
                    {
                        if (addPin)
                        {
                            virtInfo.AddPin();
                        }
                        else if (virtInfo.IsPinned)
                        {
                            if (virtInfo.RemovePin() == 0)
                            {
                                // ElementFactory is invoked during the measure pass.
                                // We will clear the element then.
                                repeater.InvalidateMeasure();
                            }
                        }
                    }
                }

                child = parent;
                parent = child.GetVisualParent();
            }
        }

        public void OnItemsSourceChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    {
                        var newIndex = args.NewStartingIndex;
                        var newCount = args.NewItems!.Count;
                        EnsureFirstLastRealizedIndices();
                        if (newIndex <= _lastRealizedElementIndexHeldByLayout)
                        {
                            _lastRealizedElementIndexHeldByLayout += newCount;
                            foreach (var element in _owner.Children)
                            {
                                var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
                                var dataIndex = virtInfo.Index;

                                if (virtInfo.IsRealized && dataIndex >= newIndex)
                                {
                                    UpdateElementIndex(element, virtInfo, dataIndex + newCount);
                                }
                            }
                        }
                        else
                        {
                            for (var i = 0; i < _pinnedPool.Count; ++i)
                            {
                                var elementInfo = _pinnedPool[i];
                                var virtInfo = elementInfo.VirtualizationInfo;
                                var dataIndex = virtInfo.Index;

                                if (virtInfo.IsRealized && dataIndex >= newIndex)
                                {
                                    var element = elementInfo.PinnedElement;
                                    UpdateElementIndex(element, virtInfo, dataIndex + newCount);
                                }
                            }
                        }
                        break;
                    }

                case NotifyCollectionChangedAction.Move:
                    {
                        var oldIndex = args.OldStartingIndex;
                        var newIndex = args.NewStartingIndex;
                        if (oldIndex == newIndex) break;

                        // Children also contains every pinned element: remap each container exactly once.
                        foreach (var element in _owner.Children)
                        {
                            var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
                            if (!virtInfo.IsRealized) continue;

                            var dataIndex = virtInfo.Index;
                            if (dataIndex == oldIndex)
                            {
                                UpdateElementIndex(element, virtInfo, newIndex);
                            }
                            else if (oldIndex < newIndex && dataIndex > oldIndex && dataIndex <= newIndex)
                            {
                                UpdateElementIndex(element, virtInfo, dataIndex - 1);
                            }
                            else if (oldIndex > newIndex && dataIndex >= newIndex && dataIndex < oldIndex)
                            {
                                UpdateElementIndex(element, virtInfo, dataIndex + 1);
                            }
                        }

                        InvalidateRealizedIndicesHeldByLayout();
                        break;
                    }

                case NotifyCollectionChangedAction.Replace:
                    {
                        var oldStartIndex = args.OldStartingIndex;
                        var newStartingIndex = args.NewStartingIndex;
                        var oldCount = args.OldItems!.Count;
                        var newCount = args.NewItems!.Count;
                        if (oldStartIndex != newStartingIndex)
                        {
                            throw new NotSupportedException("Replace is only allowed with OldStartingIndex equals to NewStartingIndex.");
                        }

                        if (oldCount == 0)
                        {
                            throw new NotSupportedException("Replace notification with args.OldItemsCount value of 0 is not allowed. Use Insert action instead.");
                        }

                        if (newCount == 0)
                        {
                            throw new NotSupportedException("Replace notification with args.NewItemCount value of 0 is not allowed. Use Remove action instead.");
                        }

                        int countChange = newCount - oldCount;
                        if (countChange != 0)
                        {
                            foreach (var element in _owner.Children)
                            {
                                var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
                                var dataIndex = virtInfo.Index;

                                if (virtInfo.IsRealized)
                                {
                                    if (dataIndex >= oldStartIndex + oldCount)
                                    {
                                        UpdateElementIndex(element, virtInfo, dataIndex + countChange);
                                    }
                                }
                            }

                            EnsureFirstLastRealizedIndices();
                            _lastRealizedElementIndexHeldByLayout += countChange;
                        }
                        break;
                    }

                case NotifyCollectionChangedAction.Remove:
                    {
                        var oldStartIndex = args.OldStartingIndex;
                        var oldCount = args.OldItems!.Count;
                        foreach (var element in _owner.Children)
                        {
                            var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
                            var dataIndex = virtInfo.Index;

                            if (virtInfo.IsRealized)
                            {
                                if (virtInfo.AutoRecycleCandidate && oldStartIndex <= dataIndex && dataIndex < oldStartIndex + oldCount)
                                {
                                    _owner.ClearElementImpl(element);
                                }
                                else if (dataIndex >= (oldStartIndex + oldCount))
                                {
                                    UpdateElementIndex(element, virtInfo, dataIndex - oldCount);
                                }
                            }
                        }

                        InvalidateRealizedIndicesHeldByLayout();
                        break;
                    }

                case NotifyCollectionChangedAction.Reset:
                    foreach (var element in _owner.Children)
                    {
                        var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
                        if (virtInfo.IsRealized && virtInfo.AutoRecycleCandidate)
                        {
                            _owner.ClearElementImpl(element);
                        }
                    }

                    InvalidateRealizedIndicesHeldByLayout();
                    break;
            }
        }

        private void EnsureFirstLastRealizedIndices()
        {
            if (_firstRealizedElementIndexHeldByLayout == FirstRealizedElementIndexDefault)
            {
                // This will ensure that the indexes are updated.
                GetElementIfAlreadyHeldByLayout(0);
            }
        }

        public void OnLayoutChanging()
        {
        }

        public void OnOwnerArranged()
        {
            if (_isDataSourceStableResetPending)
            {
                _isDataSourceStableResetPending = false;

                foreach (var entry in _resetPool)
                {
                    // TODO: Task 14204306: ItemsRepeater: Find better focus candidate when focused element is deleted in the ItemsSource.
                    // Focused element is getting cleared. Need to figure out semantics on where
                    // focus should go when the focused element is removed from the data collection.
                    ClearElement(entry.Value, true);
                }

                _resetPool.Clear();
                InvalidateRealizedIndicesHeldByLayout();
            }
        }

        // We optimize for the case where index is not realized to return null as quickly as we can.
        // Flow layouts manage containers on their own and will never ask for an index that is already realized.
        // If an index that is realized is requested by the layout, we unfortunately have to walk the
        // children. Not ideal, but a reasonable default to provide consistent behavior between virtualizing
        // and non-virtualizing hosts.
        private Control? GetElementIfAlreadyHeldByLayout(int index)
        {
            Control? element = null;

            bool cachedFirstLastIndicesInvalid = _firstRealizedElementIndexHeldByLayout == FirstRealizedElementIndexDefault;
            bool isRequestedIndexInRealizedRange = _firstRealizedElementIndexHeldByLayout <= index && index <= _lastRealizedElementIndexHeldByLayout;

            if (cachedFirstLastIndicesInvalid || isRequestedIndexInRealizedRange)
            {
                foreach (var child in _owner.Children)
                {
                    var virtInfo = ItemsRepeater.TryGetVirtualizationInfo(child);
                    if (virtInfo?.IsHeldByLayout == true)
                    {
                        // Only give back elements held by layout. If someone else is holding it, they will be served by other methods.
                        int childIndex = virtInfo.Index;
                        _firstRealizedElementIndexHeldByLayout = Math.Min(_firstRealizedElementIndexHeldByLayout, childIndex);
                        _lastRealizedElementIndexHeldByLayout = Math.Max(_lastRealizedElementIndexHeldByLayout, childIndex);
                        if (virtInfo.Index == index)
                        {
                            element = child;
                            // If we have valid first/last indices, we don't have to walk the rest, but if we 
                            // do not, then we keep walking through the entire children collection to get accurate
                            // indices once.
                            if (!cachedFirstLastIndicesInvalid)
                            {
                                break;
                            }
                        }
                    }
                }
            }

            return element;
        }

        private Control? GetElementFromUniqueIdResetPool(int index)
        {
            Control? element = null;
            // See if you can get it from the reset pool.
            if (_isDataSourceStableResetPending)
            {
                element = _resetPool.Remove(index);
                if (element != null)
                {
                    // Make sure that the index is updated to the current one
                    var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
                    virtInfo.MoveOwnershipToLayoutFromUniqueIdResetPool();
                    UpdateElementIndex(element, virtInfo, index);

                    // Update realized indices
                    _firstRealizedElementIndexHeldByLayout = Math.Min(_firstRealizedElementIndexHeldByLayout, index);
                    _lastRealizedElementIndexHeldByLayout = Math.Max(_lastRealizedElementIndexHeldByLayout, index);
                }
            }

            return element;
        }

        private Control? GetElementFromPinnedElements(int index)
        {
            Control? element = null;

            // See if you can find something among the pinned elements.
            for (var i = 0; i < _pinnedPool.Count; ++i)
            {
                var elementInfo = _pinnedPool[i];
                var virtInfo = elementInfo.VirtualizationInfo;

                if (virtInfo.Index == index)
                {
                    _pinnedPool.RemoveAt(i);
                    element = elementInfo.PinnedElement;
                    elementInfo.VirtualizationInfo.MoveOwnershipToLayoutFromPinnedPool();

                    // Update realized indices
                    _firstRealizedElementIndexHeldByLayout = Math.Min(_firstRealizedElementIndexHeldByLayout, index);
                    _lastRealizedElementIndexHeldByLayout = Math.Max(_lastRealizedElementIndexHeldByLayout, index);
                    break;
                }
            }

            return element;
        }

        // There are several cases handled here with respect to which element gets returned and when DataContext is modified.
        //
        // 1. If there is no ItemTemplate:
        //    1.1 If data is an Control -> the data is returned
        //    1.2 If data is not an Control -> a default DataTemplate is used to fetch element and DataContext is set to data
        //
        // 2. If there is an ItemTemplate:
        //    2.1 If data is not an Control -> Element is fetched from ElementFactory and DataContext is set to the data
        //    2.2 If data is an Control:
        //        2.2.1 If Element returned by the ElementFactory is the same as the data -> Element (a.k.a. data) is returned as is
        //        2.2.2 If Element returned by the ElementFactory is not the same as the data
        //                 -> Element that is fetched from the ElementFactory is returned and
        //                    DataContext is set to the data's DataContext (if it exists), otherwise it is set to the data itself
        private Control GetElementFromElementFactory(int index)
        {
            // The view generator is the provider of last resort.
            var data = _owner.ItemsSourceView!.GetAt(index);
            var providedElementFactory = _owner.ItemTemplateShim;

            IElementFactory GetElementFactory()
            {
                if (providedElementFactory == null)
                {
                    var factory = FuncDataTemplate.Default;
                    _owner.ItemTemplate = factory;
                    return _owner.ItemTemplateShim!;
                }

                return providedElementFactory;
            }

            Control GetElement()
            {
                if (providedElementFactory == null)
                {
                    if (data is Control dataAsElement)
                    {
                        return dataAsElement;
                    }
                }

                var elementFactory = GetElementFactory();
                var args = _elementFactoryGetArgs ??= new ElementFactoryGetArgs();

                try
                {
                    args.Data = data;
                    args.Parent = _owner;
                    args.Index = index;
                    return elementFactory.GetElement(args);
                }
                finally
                {
                    args.Data = null;
                    args.Parent = null;
                }
            }

            var element = GetElement();

            var virtInfo = ItemsRepeater.GetVirtualizationInfo(element);
            // Clear flag
            virtInfo.MustClearDataContext = false;

            if (data != element)
            {
                // Prepare the element
                element.SetCurrentValue(StyledElement.DataContextProperty, data);
                virtInfo.MustClearDataContext = true;
            }

            virtInfo.MoveOwnershipToLayoutFromElementFactory(
                            index,
                            string.Empty);

            // The view generator is the only provider that prepares the element.
            var repeater = _owner;

            // Add the element to the children collection here before raising OnElementPrepared so 
            // that handlers can walk up the tree in case they want to find their IndexPath in the 
            // nested case.
            var children = repeater.Children;
            if (element.GetVisualParent() != repeater)
            {
                children.Add(element);
            }

            if (!element.IsVisible)
            {
                element.SetCurrentValue(Visual.IsVisibleProperty, true);
            }

            repeater.OnElementPrepared(element, virtInfo);

            // Update realized indices
            _firstRealizedElementIndexHeldByLayout = Math.Min(_firstRealizedElementIndexHeldByLayout, index);
            _lastRealizedElementIndexHeldByLayout = Math.Max(_lastRealizedElementIndexHeldByLayout, index);

            return element;
        }

        private bool ClearElementToUniqueIdResetPool(Control element, VirtualizationInfo virtInfo)
        {
            if (_isDataSourceStableResetPending)
            {
                _resetPool.Add(element);
                virtInfo.MoveOwnershipToUniqueIdResetPoolFromLayout();
            }

            return _isDataSourceStableResetPending;
        }

        private bool ClearElementToPinnedPool(Control element, VirtualizationInfo virtInfo, bool isClearedDueToCollectionChange)
        {
            bool moveToPinnedPool =
                !isClearedDueToCollectionChange && virtInfo.IsPinned;

            if (moveToPinnedPool)
            {
                _pinnedPool.Add(new PinnedElementInfo(element));
                virtInfo.MoveOwnershipToPinnedPool();
            }

            return moveToPinnedPool;
        }

        private void UpdateFocusedElement()
        {
            Control? focusedElement = null;

            if (TopLevel.GetTopLevel(_owner)?.FocusManager?.GetFocusedElement() is Visual child)
            {
                var parent = child.GetVisualParent();
                var owner = _owner;

                // Find out if the focused element belongs to one of our direct
                // children.
                while (parent != null)
                {
                    if (parent is ItemsRepeater repeater)
                    {
                        if (repeater == owner &&
                            child is Control element &&
                            ItemsRepeater.GetVirtualizationInfo(element).IsRealized)
                        {
                            focusedElement = element;
                        }

                        break;
                    }

                    child = parent;
                    parent = child.GetVisualParent();
                }
            }

            SetFocusedElement(focusedElement);
        }

        private void SetFocusedElement(Control? focusedElement)
        {
            // This is the single owner of the focus pin, including recycling and focus events.
            if (_lastFocusedElement != focusedElement)
            {
                if (_lastFocusedElement != null)
                {
                    UpdatePin(_lastFocusedElement, false /* addPin */);
                }

                if (focusedElement != null)
                {
                    UpdatePin(focusedElement, true /* addPin */);
                }

                _lastFocusedElement = focusedElement;
            }
        }

        private void OnFocusChanged(object? sender, RoutedEventArgs e)
        {
            if (_pendingFocusSource is { } expected &&
                TopLevel.GetTopLevel(_owner)?.FocusManager?.GetFocusedElement() is { } focused &&
                !ReferenceEquals(focused, expected))
            {
                _pendingFocusSource = null;
                ++_focusTransferRevision;
            }
            UpdateFocusedElement();
        }

        private void EnsureEventSubscriptions()
        {
            if (!_eventsSubscribed)
            {
                _owner.GotFocus += OnFocusChanged;
                _owner.LostFocus += OnFocusChanged;
                _eventsSubscribed = true;
            }
        }

        private void UpdateElementIndex(Control element, VirtualizationInfo virtInfo, int index)
        {
            var oldIndex = virtInfo.Index;
            if (oldIndex != index)
            {
                virtInfo.UpdateIndex(index);
                _owner.OnElementIndexChanged(element, oldIndex, index);
            }
        }

        private void InvalidateRealizedIndicesHeldByLayout()
        {
            _firstRealizedElementIndexHeldByLayout = FirstRealizedElementIndexDefault;
            _lastRealizedElementIndexHeldByLayout = LastRealizedElementIndexDefault;
        }

        private struct PinnedElementInfo
        {
            public PinnedElementInfo(Control element)
            {
                PinnedElement = element;
                VirtualizationInfo = ItemsRepeater.GetVirtualizationInfo(element);
            }

            public Control PinnedElement { get; }
            public VirtualizationInfo VirtualizationInfo { get; }
        }
    }
}
