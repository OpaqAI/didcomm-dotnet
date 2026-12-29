using System.Net;
using AwesomeAssertions;
using DidComm.Transports;
using Xunit;

namespace DidComm.Tests.Transports;

/// <summary>
/// <see cref="UntrustedUri"/> answers for the text on which .NET 10's own parser throws an
/// <see cref="IndexOutOfRangeException"/>. On .NET 11 the parser takes the same text for a <c>file:</c>
/// address, which no transport sends to; the assertions allow that, so they hold on both.
/// </summary>
public sealed class UntrustedUriTests
{
    /// <summary>The inputs of both upstream reports, and every bidirectional control character after <c>file://</c>.</summary>
    public static TheoryData<string> ParserThrows => new()
    {
        // https://github.com/dotnet/runtime/issues/137401
        "//\u200F", "\\\\\u200F", "/\\\u200F", " //\u200F", "//\u200E", "//\u202E",
        // https://github.com/dotnet/runtime/issues/1487
        "/\\\u200E//", "\\/\u200E", "/\\\\-\u0100\r", "\\\\\\\\\\\u200E",
        "file://\u200E", "file://\u200F", "file://\u202A", "file://\u202B", "file://\u202C", "file://\u202D", "file://\u202E",
    };

    [Theory]
    [MemberData(nameof(ParserThrows))]
    public void Text_the_parser_throws_on_is_no_address_or_a_file_one(string text)
    {
        var answer = UntrustedUri.TryCreate(text, out var uri);

        answer.Should().Be(uri is not null);
        (uri is null || uri.IsFile).Should().BeTrue();
    }

    [Theory]
    [InlineData("file://\u200F")]
    [InlineData("\\\\\u200F")]
    public void A_Location_the_parser_throws_on_names_nothing_or_a_file(string location)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        response.Headers.TryAddWithoutValidation("Location", location).Should().BeTrue();

        var answer = UntrustedUri.TryReadLocation(new Uri("https://first.example/a/inbox"), response.Headers, out var next);

        answer.Should().Be(next is not null);
        (next is null || next.IsFile).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://mediator.example/didcomm", true)]
    [InlineData("inbox/didcomm", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Everything_else_is_what_the_parser_says(string? text, bool usable)
    {
        UntrustedUri.TryCreate(text, out var uri).Should().Be(usable);

        uri?.OriginalString.Should().Be(text);
        (uri is not null).Should().Be(usable);
    }

    [Theory]
    [InlineData("//[bad", null)] // the header reads, and resolving it fails
    [InlineData(null, null)]     // no Location
    [InlineData("moved", "https://first.example/a/moved")]
    [InlineData("https://second.example/inbox", "https://second.example/inbox")]
    public void A_Location_is_resolved_or_names_nothing(string? location, string? expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        if (location is not null)
            response.Headers.TryAddWithoutValidation("Location", location).Should().BeTrue();

        var usable = UntrustedUri.TryReadLocation(new Uri("https://first.example/a/inbox"), response.Headers, out var next);

        usable.Should().Be(expected is not null);
        next?.ToString().Should().Be(expected);
        (next is not null).Should().Be(usable);
    }
}
