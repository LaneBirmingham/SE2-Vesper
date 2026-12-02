using System.Security.Principal;
using Vesper.Core.Link;

namespace Vesper.Core.Tests;

/// <summary>Who the CLI talks to over the pipe (a real pipe from this user: Vesper.Cli.Tests' LinkTests).</summary>
public class LinkClientTests
{
    [Fact]
    public void Only_a_pipe_of_this_user_is_talked_to()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var me = WindowsIdentity.GetCurrent();
        Assert.True(PipeTransport.TrustedOwner(me.User));
        Assert.True(PipeTransport.TrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null))); // an elevated game
        Assert.False(PipeTransport.TrustedOwner(new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-1001"))); // another account
        Assert.False(PipeTransport.TrustedOwner(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
        Assert.False(PipeTransport.TrustedOwner(null)); // unreadable
    }
}
