using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace ClipForge.App;

/// <summary>The name of a channel as a link. An ordinary button tells a screen reader "channelone" for "channel_one": "_" is the sign of an access key.</summary>
internal sealed class ChannelLink : Button
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Button owner) : ButtonAutomationPeer(owner)
    {
        protected override string GetNameCore() => (string)((Button)Owner).Content;
    }
}
