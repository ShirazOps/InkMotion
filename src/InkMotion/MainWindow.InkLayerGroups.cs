using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace InkMotion;

public sealed partial class MainWindow
{
    private bool _refreshingInkLayerGroups;
    private List<string?> _inkGroupIds = [];
    private string? SelectedGroupId(ComboBox selector) => _inkGroupIds.ElementAtOrDefault(selector.SelectedIndex);
    private InkLayerGroup? SelectedInkGroup
    {
        get
        {
            if (InkLayerGroupSelector is null) return null;
            string? id = SelectedGroupId(InkLayerGroupSelector);
            return _inkLayerGroups.FirstOrDefault(group => group.Id == id);
        }
    }

    private void UpdateGroupMembership()
    {
        string? id = CurrentInkLayer.GroupId;
        string path = InkLayerGrouping.Path(_inkLayerGroups, id);
        bool hidden = !InkGroupLayout.Resolve(_inkLayerGroups)[id].IsVisible;
        InkLayerGroupMembershipText.Text = hidden ? $"Selected layer: {path} (hidden by group)" : $"Selected layer: {path}";
    }

    private void RefreshInkLayerGroups(string? selectedId = null)
    {
        if (InkLayerGroupSelector is null || InkLayerGroupParentSelector is null)
        {
            return;
        }

        UpdateGroupMembership();
        // An automation command can arrive while the popup still owns the item containers.
        if (InkLayerGroupSelector.IsDropDownOpen || InkLayerGroupParentSelector.IsDropDownOpen)
        {
            InkLayerGroupSelector.IsDropDownOpen = false;
            InkLayerGroupParentSelector.IsDropDownOpen = false;
            if (!DispatcherQueue.TryEnqueue(() => RefreshInkLayerGroups(selectedId)))
                StatusText.Text = "Could not refresh ink group choices.";
            return;
        }

        _refreshingInkLayerGroups = true;
        try
        {
            _inkGroupIds = [null, .. _inkLayerGroups.Select(group => group.Id)];
            var lookup = _inkLayerGroups.ToDictionary(group => group.Id, StringComparer.Ordinal);
            var choices = _inkGroupIds.Select(id => InkLayerGrouping.Path(lookup, id)).ToList();
            InkLayerGroupSelector.ItemsSource = choices;
            InkLayerGroupSelector.SelectedIndex = Math.Max(0, _inkGroupIds.IndexOf(selectedId));
            InkLayerGroupParentSelector.ItemsSource = choices;
            InkLayerGroupParentSelector.SelectedIndex = 0;
            UpdateInkGroupControls();
        }
        finally
        {
            _refreshingInkLayerGroups = false;
        }
    }

    private void UpdateInkGroupControls()
    {
        InkLayerGroup? group = SelectedInkGroup;
        InkLayerGroupNameBox.Text = group?.Name ?? "";
        InkGroupProperties.Visibility = group is null ? Visibility.Collapsed : Visibility.Visible;
        InkGroupVisibilityButton.Content = group?.IsVisible == false ? "Show group" : "Hide group";
        UpdateInkGroupTransformControls(group);
        InkTrackCanvas?.Invalidate();
    }

    private void UpdateInkGroupTransformControls(InkLayerGroup? group)
    {
        int frame = _playheadFramePosition;
        bool animated = group is not null && group.TransformKeyframes.Count > 0;
        InkGroupTransform value = group is null ? new(0, 0, 0, 1) : InkGroupTransformKeyframes.GetValue(group, frame);
        InkGroupXBox.Value = value.OffsetX * 100;
        InkGroupYBox.Value = value.OffsetY * 100;
        InkGroupAngleBox.Value = value.RotationDegrees;
        InkGroupScaleBox.Value = value.Scale * 100;
        bool onKey = group is not null && InkGroupTransformKeyframes.IndexAtFrame(group, frame) >= 0;
        ApplyInkGroupTransformButton.Content = animated ? "Set keyframe" : "Apply transform";
        AddInkGroupKeyframeButton.Visibility = animated ? Visibility.Collapsed : Visibility.Visible;
        RemoveInkGroupKeyframeButton.IsEnabled = onKey;
        PreviousInkGroupKeyframeButton.IsEnabled = FindInkGroupKeyframe(group, next: false) is not null;
        NextInkGroupKeyframeButton.IsEnabled = FindInkGroupKeyframe(group, next: true) is not null;
        InkGroupKeyframeStatus.Text = !animated ? "Static transform" :
            onKey ? $"Transform keyframe at frame {frame + 1}." : $"Animated transform at frame {frame + 1}.";
    }

    private InkGroupTransformKeyframe? FindInkGroupKeyframe(InkLayerGroup? group, bool next)
    {
        if (group is null || group.TransformKeyframes.Count == 0) return null;
        int duration = InkTimeline.GetTotalExposureFrames(_frames);
        return next
            ? group.TransformKeyframes.Find(key => key.Frame > _playheadFramePosition && key.Frame < duration)
            : group.TransformKeyframes.FindLast(key => key.Frame < _playheadFramePosition && key.Frame < duration);
    }

    private void InkLayerGroup_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingInkLayerGroups && !_isInitialising)
        {
            UpdateInkGroupControls();
        }
    }

    private bool EditInkGroup(Action change, string message)
    {
        PausePlayback();
        FinishActiveEdit();
        BeginEdit();
        try
        {
            change();
        }
        catch (InvalidOperationException ex)
        {
            CommitEdit();
            StatusText.Text = ex.Message;
            return false;
        }
        MarkEditChanged();
        CommitEdit();
        RefreshTimeline();
        RenderCurrentInk();
        StatusText.Text = message;
        return true;
    }

    private void AddInkLayerGroup_Click(object sender, RoutedEventArgs e)
    {
        string name = InkLayerGroupNameBox.Text.Trim();
        if (name.Length == 0 || _inkLayerGroups.Count >= InkLayerGrouping.MaximumGroups)
        {
            StatusText.Text = "Enter a group name; at most 1,000 groups are allowed.";
            return;
        }
        string? parentId = SelectedGroupId(InkLayerGroupSelector);
        var group = new InkLayerGroup { Name = name, ParentId = parentId };
        var candidate = _inkLayerGroups.ToList();
        candidate.Add(group);
        if (InkLayerGrouping.Validate(candidate, _inkLayers) is string error)
        {
            StatusText.Text = error;
            return;
        }
        if (EditInkGroup(() => _inkLayerGroups.Add(group), "Ink group added."))
            RefreshInkLayerGroups(group.Id);
    }

    private void RenameInkLayerGroup_Click(object sender, RoutedEventArgs e)
    {
        InkLayerGroup? group = SelectedInkGroup;
        string name = InkLayerGroupNameBox.Text.Trim();
        if (group is null || name.Length == 0)
        {
            StatusText.Text = "Select a group and enter a name.";
            return;
        }
        if (group.Name == name)
        {
            StatusText.Text = "Group name is unchanged.";
            return;
        }
        if (EditInkGroup(() => group.Name = name, "Ink group renamed."))
            RefreshInkLayerGroups(group.Id);
    }

    private void MoveInkLayerGroup_Click(object sender, RoutedEventArgs e)
    {
        string? parentId = SelectedGroupId(InkLayerGroupParentSelector);
        InkLayerGroup? group = SelectedInkGroup;
        if (group is null || group.ParentId == parentId)
        {
            StatusText.Text = "Select a group and a different parent.";
            return;
        }
        if (EditInkGroup(() => InkLayerGrouping.MoveGroup(_inkLayerGroups, _inkLayers, group.Id, parentId),
            "Ink group moved; its local transform is unchanged."))
            RefreshInkLayerGroups(group.Id);
    }

    private void UngroupInkLayerGroup_Click(object sender, RoutedEventArgs e)
    {
        InkLayerGroup? group = SelectedInkGroup;
        if (group is null)
        {
            StatusText.Text = "Select a group to ungroup.";
            return;
        }
        if (EditInkGroup(() => InkLayerGrouping.Ungroup(_inkLayerGroups, _inkLayers, group.Id),
            "Group and its transform removed; its children moved to the parent."))
            RefreshInkLayerGroups(group.ParentId);
    }

    private void MoveInkLayerToGroup_Click(object sender, RoutedEventArgs e)
    {
        string? id = SelectedGroupId(InkLayerGroupSelector);
        if (InkLayerGroupSelector.SelectedIndex != 0 && SelectedInkGroup is null)
        {
            StatusText.Text = "Select an existing group or No group.";
            return;
        }
        if (CurrentInkLayer.IsLocked)
        {
            StatusText.Text = "Unlock the selected layer before moving it.";
            return;
        }
        if (CurrentInkLayer.GroupId == id)
        {
            StatusText.Text = "Layer is already in that group.";
            return;
        }
        InkLayerGroupSelector.IsDropDownOpen = false;
        if (EditInkGroup(() => CurrentInkLayer.GroupId = id, "Ink layer moved; drawing order is unchanged."))
            UpdateGroupMembership();
    }

    private void InkGroupVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedInkGroup is not { } group) return;
        if (EditInkGroup(() => group.IsVisible = !group.IsVisible,
            group.IsVisible ? "Group hidden." : "Group shown unless a parent is hidden."))
        {
            UpdateGroupMembership();
            UpdateInkGroupControls();
        }
    }

    private void TransformInkGroup_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        if (SelectedInkGroup is not { } group) return;
        bool reset = sender is Button { Tag: "reset" };
        bool animate = group.TransformKeyframes.Count > 0 || sender is Button { Tag: "animate" };
        int frame = _playheadFramePosition;
        InkLayerGroup updated = InkLayerGrouping.Clone(group);
        InkGroupTransform value = reset ? new(0, 0, 0, 1) :
            new(InkGroupXBox.Value / 100, InkGroupYBox.Value / 100, InkGroupAngleBox.Value, InkGroupScaleBox.Value / 100);
        int currentKey = InkGroupTransformKeyframes.IndexAtFrame(group, frame);
        if (animate ? currentKey >= 0 && group.TransformKeyframes[currentKey].Transform == value :
            InkGroupTransformKeyframes.GetStaticValue(group) == value)
        {
            UpdateInkGroupControls();
            StatusText.Text = "Group transform is unchanged.";
            return;
        }
        if (animate)
            InkGroupTransformKeyframes.SetAtFrame(updated, frame, value);
        else
            InkGroupTransformKeyframes.SetStaticValue(updated, value);

        if (EditInkGroup(() => InkLayerGrouping.UpdateGroup(_inkLayerGroups, _inkLayers, updated),
            animate ? $"Group transform keyframe set at frame {frame + 1}." :
                reset ? "Group transform reset." : "Group transform applied."))
            UpdateInkGroupControls();
    }

    private void RemoveInkGroupKeyframe_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        if (SelectedInkGroup is not { } group) return;
        InkLayerGroup updated = InkLayerGrouping.Clone(group);
        if (!InkGroupTransformKeyframes.TryRemoveAtFrame(updated, _playheadFramePosition)) return;
        if (EditInkGroup(() => InkLayerGrouping.UpdateGroup(_inkLayerGroups, _inkLayers, updated),
            updated.TransformKeyframes.Count == 0 ? "Last keyframe removed; its transform is now static." :
                "Group transform keyframe removed."))
            UpdateInkGroupControls();
    }

    private void NavigateInkGroupKeyframe_Click(object sender, RoutedEventArgs e)
    {
        PausePlayback();
        if (FindInkGroupKeyframe(SelectedInkGroup, sender is Button { Tag: "next" }) is { } key)
        {
            FinishActiveEdit();
            SelectTimelineFrame(key.Frame);
        }
    }

    private void OrderInkGroup_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedInkGroup is not { } group) return;
        if (_compositeGraph is { Enabled: true })
        {
            StatusText.Text = "The node graph controls compositing order. Disable it before moving a group in the layer stack.";
            return;
        }
        bool raise = sender is Button { Tag: "raise" };
        if (EditInkGroup(() => InkLayerGrouping.MoveInStack(_inkLayerGroups, _inkLayers, group.Id, raise),
            raise ? "Group raised." : "Group lowered."))
            RefreshInkLayers(group.Id);
    }
}
