using Launcher.Connector.Core;

namespace Launcher.Connector.Tests;

public sealed class TerminalWindowSizeTests
{
    [Fact]
    public void A_resize_while_connecting_is_kept_and_sent_once_the_terminal_opens()
    {
        var size = new TerminalWindowSize(80, 24);

        // la finestra cambia mentre il server non ha ancora aperto il terminale: niente da inviare
        Assert.Null(size.Request(236, 30));
        Assert.Equal((236, 30), size.Current);

        // il terminale era stato chiesto con la misura vecchia: va corretto subito
        Assert.Equal((236, 30), size.Opened((80, 24)));
    }

    [Fact]
    public void Nothing_is_sent_when_the_terminal_opens_with_the_current_size()
    {
        var size = new TerminalWindowSize(80, 24);
        size.Request(120, 40);

        Assert.Null(size.Opened(size.Current));
    }

    [Fact]
    public void Once_open_every_real_change_is_sent_and_repeats_are_skipped()
    {
        var size = new TerminalWindowSize(80, 24);
        size.Opened((80, 24));

        Assert.Equal((100, 30), size.Request(100, 30));
        Assert.Null(size.Request(100, 30));
        Assert.Equal((90, 30), size.Request(90, 30));
    }

    [Fact]
    public void Impossible_sizes_are_clamped()
    {
        var size = new TerminalWindowSize(0, -5);

        Assert.Equal((2, 1), size.Current);
        Assert.Null(size.Request(100_000, 100_000));
        Assert.Equal((1000, 1000), size.Current);
    }
}
