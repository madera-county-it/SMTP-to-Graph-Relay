using Microsoft.Graph.Models;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace SmtpToGraphRelay.Tests;

public class RecipientPolicyTests
{
    private static RecipientPolicy Policy(Action<StrictModeOption>? configure = null)
    {
        var options = new StrictModeOption { Enabled = true };
        configure?.Invoke(options);
        return new RecipientPolicy(MsOptions.Create(options));
    }

    private static Recipient R(string address) => new() { EmailAddress = new EmailAddress { Address = address } };

    private static Message Message(string[] to, string[]? cc = null, string[]? bcc = null, BodyType bodyType = BodyType.Text, string body = "hello") => new()
    {
        Subject = "Report",
        Body = new ItemBody { ContentType = bodyType, Content = body },
        ToRecipients = to.Select(R).ToList(),
        CcRecipients = (cc ?? []).Select(R).ToList(),
        BccRecipients = (bcc ?? []).Select(R).ToList(),
    };

    private static IEnumerable<string?> Addresses(List<Recipient>? list) => (list ?? []).Select(r => r.EmailAddress?.Address);

    [Fact]
    public void Disabled_AllowsEveryone()
    {
        var policy = Policy(o => o.Enabled = false);

        Assert.True(policy.IsAllowed("user@example.com"));
    }

    [Theory]
    [InlineData("user1@example.org", true)]
    [InlineData("USER1@Example.Org", true)]
    [InlineData("user2@example.org", false)]
    [InlineData("x@team.example.org", true)]
    [InlineData("x@sub.team.example.org", false)]
    [InlineData("x@example.org", false)]
    public void Allowlist_MatchesAddressesAndExactDomains(string address, bool allowed)
    {
        var policy = Policy(o => o.AllowedRecipients = ["user1@example.org", "@team.example.org"]);

        Assert.Equal(allowed, policy.IsAllowed(address));
    }

    [Fact]
    public void Allowlist_EmptyList_BlocksEveryone()
    {
        Assert.False(Policy().IsAllowed("user1@example.org"));
    }

    [Fact]
    public void BlockedEntry_WinsOverAllowedDomain()
    {
        var policy = Policy(o =>
        {
            o.AllowedRecipients = ["@example.org"];
            o.BlockedRecipients = ["user2@example.org"];
        });

        Assert.True(policy.IsAllowed("user1@example.org"));
        Assert.False(policy.IsAllowed("user2@example.org"));
    }

    [Fact]
    public void Blocklist_AllowsEveryoneExceptBlocked()
    {
        var policy = Policy(o =>
        {
            o.ListMode = RecipientListMode.Blocklist;
            o.BlockedRecipients = ["@example.net", "user2@example.org"];
        });

        Assert.True(policy.IsAllowed("user1@example.org"));
        Assert.False(policy.IsAllowed("user3@example.net"));
        Assert.False(policy.IsAllowed("User2@Example.org"));
    }

    [Fact]
    public void ApplyDrop_RemovesBlockedFromAllLists()
    {
        var policy = Policy(o => o.AllowedRecipients = ["@example.org"]);
        var message = Message(["a@example.org", "x@example.net"], cc: ["y@example.net"], bcc: ["b@example.org"]);

        var result = policy.Apply(message);

        Assert.Equal(["a@example.org"], Addresses(message.ToRecipients));
        Assert.Empty(message.CcRecipients!);
        Assert.Equal(["b@example.org"], Addresses(message.BccRecipients));
        Assert.Equal(2, result.RemainingRecipients);
        Assert.Equal([new BlockedRecipient("To", "x@example.net"), new BlockedRecipient("Cc", "y@example.net")], result.Blocked);
        Assert.Equal("hello", message.Body!.Content);
    }

    [Fact]
    public void ApplyDrop_AllBlocked_LeavesNoRecipients()
    {
        var result = Policy(o => o.AllowedRecipients = ["@example.org"]).Apply(Message(["x@example.net"]));

        Assert.Equal(0, result.RemainingRecipients);
        Assert.Single(result.Blocked);
    }

    [Fact]
    public void ApplyRedirect_ReplacesBlockedWithRedirectTo_AndAddsTextBanner()
    {
        var policy = Policy(o =>
        {
            o.AllowedRecipients = ["@example.org"];
            o.BlockedAction = BlockedRecipientAction.Redirect;
            o.RedirectTo = "qa@example.org";
        });
        var message = Message(["x@example.net"], cc: ["y@example.net"]);

        var result = policy.Apply(message);

        Assert.Equal(["qa@example.org"], Addresses(message.ToRecipients));
        Assert.Empty(message.CcRecipients!);
        Assert.Equal(1, result.RemainingRecipients);
        Assert.Contains("To: x@example.net; Cc: y@example.net", message.Body!.Content);
        Assert.EndsWith("hello", message.Body.Content);
    }

    [Fact]
    public void ApplyRedirect_DoesNotDuplicateRedirectTo()
    {
        var policy = Policy(o =>
        {
            o.AllowedRecipients = ["qa@example.org"];
            o.BlockedAction = BlockedRecipientAction.Redirect;
            o.RedirectTo = "QA@example.org";
        });
        var message = Message(["qa@example.org", "x@example.net"]);

        policy.Apply(message);

        Assert.Equal(["qa@example.org"], Addresses(message.ToRecipients));
    }

    [Fact]
    public void ApplyRedirect_InsertsHtmlBannerAfterBodyTag()
    {
        var policy = Policy(o =>
        {
            o.BlockedAction = BlockedRecipientAction.Redirect;
            o.RedirectTo = "qa@example.org";
        });
        var message = Message(["x@example.net"], bodyType: BodyType.Html, body: "<html><body class=\"m\"><p>hi</p></body></html>");

        policy.Apply(message);

        Assert.StartsWith("<html><body class=\"m\"><div", message.Body!.Content);
        Assert.Contains("x@example.net", message.Body.Content);
        Assert.Contains("<p>hi</p>", message.Body.Content);
    }

    [Fact]
    public void SubjectPrefix_IsAddedOnce_WhenSomethingIsSent()
    {
        var policy = Policy(o =>
        {
            o.ListMode = RecipientListMode.Blocklist;
            o.SubjectPrefix = "[TEST] ";
        });
        var message = Message(["a@example.org"]);

        policy.Apply(message);
        policy.Apply(message);

        Assert.Equal("[TEST] Report", message.Subject);
    }

    [Fact]
    public void Disabled_ApplyChangesNothing()
    {
        var policy = Policy(o =>
        {
            o.Enabled = false;
            o.SubjectPrefix = "[TEST] ";
        });
        var message = Message(["x@example.net"]);

        var result = policy.Apply(message);

        Assert.Equal(1, result.RemainingRecipients);
        Assert.Empty(result.Blocked);
        Assert.Equal("Report", message.Subject);
    }
}
