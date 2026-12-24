using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Flower.Controls;

// Tells a screen reader only of the children it should find. What a sheet or
// a pushed screen covers stays visible, for the slide that uncovers it, and
// Avalonia reports everything visible.
internal sealed class ReachableChildrenPeer(Panel owner, Func<Control, bool> isReachable) : NoneAutomationPeer(owner)
{
    protected override IReadOnlyList<AutomationPeer>? GetChildrenCore() =>
        base.GetChildrenCore()?
            .Where(peer => peer is not ControlAutomationPeer control || isReachable(control.Owner))
            .ToList();

    /// <summary>Asks again, when what is reachable in a panel has changed.</summary>
    public static void Refresh(Panel panel) =>
        (FromElement(panel) as ReachableChildrenPeer)?.InvalidateChildren();
}
