using System;

using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Flower.Controls;

/// <summary>
/// A grid whose owner says which of its children a screen reader can reach -
/// see <see cref="ReachableChildrenPeer"/>.
/// </summary>
public sealed class CoverableGrid : Grid
{
    protected override Type StyleKeyOverride => typeof(Grid);

    /// <summary>All of them, until this is set.</summary>
    public Func<Control, bool>? IsReachable { get; set; }

    /// <summary>To be called when <see cref="IsReachable"/> would answer differently.</summary>
    public void RefreshReachable() => ReachableChildrenPeer.Refresh(this);

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new ReachableChildrenPeer(this, child => IsReachable?.Invoke(child) ?? true);
}
