using XRay.Content.Internal.Pdf;
using Xunit;
using static XRay.Content.Internal.Pdf.PdfScriptStack;
using Run = XRay.Content.Internal.Pdf.PdfScriptStack.Span;

namespace XRay.Content.Tests;

/// <summary>
/// The rule of <see cref="PdfScriptStack"/> on bare runs. The cases are those of
/// <c>xberg-native-pdf/src/extractors/text/script_stack.rs</c>.
/// </summary>
public class PdfScriptStackRuleTests
{
    private static Run S(string text, float x, float baseline, float width, float size) => new(text, x, baseline, width, size);

    private static readonly Run H = S("H", 100f, 100f, 7f, 10f);

    private static Run[] HStackWith(Run partner) =>
        new[] { S("Z", 107f, 104.2f, 4f, 7f), partner, S("2", 111f, 96f, 3.5f, 5f), S("f", 114.5f, 96f, 3f, 5f) };

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void HoldsAStackOfEightMembersAndRefusesNine(int count, bool stacked)
    {
        var candidates = Enumerable.Range(0, count)
            .Select(n => S(n.ToString(), 104f + 3f * n, 104.2f, 3f, n % 2 == 0 ? 7f : 5f)).ToArray();
        Assert.Equal(stacked ? count : 0, MembersOf(S("e", 100f, 100f, 4f, 10f), candidates).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\u2022")]
    [InlineData("ab cd")]
    [InlineData("\u239e")]
    public void StacksWhenTheOnlyPartnerIsNotCompact(string text) =>
        Assert.Equal(new[] { 0, 2, 3 }, MembersOf(H, HStackWith(S(text, 107f, 100.5f, 4f, 7f))));

    [Theory]
    [InlineData("x", 112.6f, 103f, 5f, 0)]
    [InlineData("x", 112.8f, 103f, 5f, -1)]
    [InlineData("x", 109.3f, 103f, 5f, 0)]
    [InlineData("x", 109.1f, 103f, 5f, -1)]
    [InlineData("x", 110.2f, 103f, 5.1f, 0)]
    [InlineData("x", 110.2f, 103f, 5.5f, -1)]
    [InlineData("x", 110.2f, 103f, 6f, -1)]
    [InlineData("p", 110.2f, 95f, 5f, -1)]
    [InlineData("p", 107.3f, 95f, 5f, -1)]
    public void HangsAScriptFromAnExponentItTouchesAndIsSmallerThan(string text, float x, float baseline, float size, int parent) =>
        Assert.Equal(parent, ParentsOf(S("R", 100f, 100f, 7f, 10f), new[] { S("n", 107f, 104.3f, 3.2f, 6f), S(text, x, baseline, 2.4f, size) })[1]);

    [Fact]
    public void AttachesTheOuterSignToItsRaisedParentAndKeepsTheLowerChainSeparate()
    {
        var root = S("\u03b3", 0f, 0f, 6.07f, 11.9552f);
        var candidates = new[]
        {
            S("k", 6.07f, -3.88f, 4.62f, 7.9701f), S("j", 6.72f, 5.67f, 3.88f, 7.9701f),
            S("+", 10.60f, 7.94f, 5.59f, 5.9776f), S("\u2212", 10.69f, -1.61f, 5.76f, 5.9776f),
        };
        var members = MembersOf(root, candidates).ConvertAll(i => candidates[i]).ToArray();
        Assert.Equal(new[] { -1, -1, 1, 0 }, ParentsOf(root, members));
        Assert.Equal(new[] { 1, 2, 0, 3 }, ReadingOrder(root, members));
    }

    [Fact]
    public void NotStackAFractionInAnExponent()
    {
        var root = S("x", 100.0f, 100.0f, 5.0f, 10.0f);
        var candidates = new[]
        {
            S("\u2212", 105.0f, 104.0f, 3.0f, 7.0f),
            S("1", 108.5f, 107.0f, 3.0f, 5.0f),
            S("2", 108.5f, 101.5f, 3.0f, 5.0f),
        };
        Assert.Empty(MembersOf(root, candidates));
    }

    [Fact]
    public void NotStackAFractionInAnIndex()
    {
        var root = S("f", 100.0f, 100.0f, 4.0f, 10.0f);
        var candidates = new[]
        {
            S("j", 104.0f, 97.0f, 3.0f, 7.0f),
            S("+", 107.0f, 97.0f, 4.0f, 7.0f),
            S("3", 111.5f, 99.8f, 3.0f, 5.0f),
            S("2", 111.5f, 95.2f, 3.0f, 5.0f),
        };
        Assert.Empty(MembersOf(root, candidates));
    }

    [Fact]
    public void KeepASuperscriptAndSubscriptPairOnOppositeSidesOfTheBaseInAStack()
    {
        var root = S("H", 100.0f, 100.0f, 7.0f, 10.0f);
        var candidates = new[]
        {
            S("Z", 107.0f, 104.2f, 4.0f, 7.0f),
            S("2", 107.0f, 96.0f, 3.5f, 5.0f),
            S("f", 111.0f, 96.0f, 3.0f, 5.0f),
        };
        Assert.Equal(new[] { 0, 1, 2 }, MembersOf(root, candidates));
    }

    [Fact]
    public void NotTakeAnUnrelatedSpanOutsideTheStackWindowForAFractionPartner()
    {
        var root = S("e", 100.0f, 100.0f, 4.0f, 10.0f);
        var candidates = new[]
        {
            S("q", 95.0f, 107.5f, 14.5f, 6.0f),
            S("c", 104.0f, 104.2f, 3.0f, 7.5f),
            S("1", 107.0f, 102.6f, 3.0f, 6.0f),
        };
        Assert.Equal(new[] { 1, 2 }, MembersOf(root, candidates));
    }

    [Fact]
    public void StackASuperscriptAndSubscriptOfOneSizeThatShareAnXRangeAcrossTheBase()
    {
        var root = S("H", 100.0f, 100.0f, 7.0f, 10.0f);
        var candidates = new[]
        {
            S("Z", 107.0f, 104.2f, 4.0f, 7.0f),
            S("2", 107.0f, 95.8f, 4.0f, 7.0f),
            S("f", 111.0f, 96.0f, 3.0f, 5.0f),
        };
        Assert.Equal(new[] { 0, 1, 2 }, MembersOf(root, candidates));
    }

    [Fact]
    public void TakeASameSizeSpanOnTheBaseLineUnderAMemberForItsFractionPartner()
    {
        var root = S("H", 100.0f, 100.0f, 7.0f, 10.0f);
        var candidates = new[]
        {
            S("Z", 107.0f, 104.2f, 4.0f, 7.0f),
            S("2", 107.0f, 100.5f, 4.0f, 7.0f),
            S("f", 111.0f, 103.0f, 3.0f, 5.0f),
        };
        Assert.Empty(MembersOf(root, candidates));
    }

    [Fact]
    public void StackKernedSameSizeMembersThatOverlapByAThird()
    {
        var root = S("e", 100.0f, 100.0f, 4.0f, 10.0f);
        var candidates = new[]
        {
            S("c", 104.0f, 104.9f, 3.0f, 7.0f),
            S("d", 106.0f, 101.1f, 3.0f, 7.0f),
            S("1", 109.5f, 103.0f, 3.0f, 5.0f),
        };
        Assert.Equal(new[] { 0, 1, 2 }, MembersOf(root, candidates));
    }

    [Fact]
    public void StackWhenTheOnlyPartnerIsNotSmallerThanTheBaseByTheBaseSizeFactor()
    {
        var root = S("H", 100.0f, 100.0f, 7.0f, 10.0f);
        var candidates = new[]
        {
            S("Z", 107.0f, 104.2f, 4.0f, 8.6f),
            S("q", 107.0f, 99.5f, 4.0f, 9.4f),
            S("2", 111.0f, 96.0f, 3.5f, 5.0f),
            S("f", 114.5f, 96.0f, 3.0f, 5.0f),
        };
        Assert.Equal(new[] { 0, 2, 3 }, MembersOf(root, candidates));
    }

    [Fact]
    public void StackWhenTheOnlyPartnerSitsMoreThanAnEmFromTheBaseLine()
    {
        var root = H; var candidates = HStackWith(S("q", 107.0f, 111.0f, 4.0f, 7.0f));
        Assert.Equal(new[] { 0, 2, 3 }, MembersOf(root, candidates));
    }

    [Fact]
    public void TakeASameSizeSpanOnTheBaseLineAcrossItFromAMemberForAFractionPartner()
    {
        var root = H; var candidates = HStackWith(S("q", 107.0f, 99.5f, 4.0f, 7.0f));
        Assert.Empty(MembersOf(root, candidates));
    }

    [Fact]
    public void TakeASameSizeSpanRaisedBeyondTheMembersReachForAFractionPartner()
    {
        var root = H; var candidates = HStackWith(S("q", 107.0f, 107.9f, 4.0f, 7.0f));
        Assert.Empty(MembersOf(root, candidates));
    }

    [Fact]
    public void StackWhenTheOnlyPartnerDiffersInSizeFromTheMember()
    {
        var root = H; var candidates = HStackWith(S("q", 107.0f, 100.6f, 4.0f, 5.0f));
        Assert.Equal(new[] { 0, 2, 3 }, MembersOf(root, candidates));
    }

    [Fact]
    public void StackSameSizeMembersOverOneXRangeWhoseBaselinesAreClose()
    {
        var root = S("e", 100.0f, 100.0f, 4.0f, 10.0f);
        var candidates = new[]
        {
            S("c", 104.0f, 104.9f, 3.0f, 7.0f),
            S("d", 104.0f, 103.5f, 3.0f, 7.0f),
            S("1", 107.5f, 103.0f, 3.0f, 5.0f),
        };
        Assert.Equal(new[] { 0, 1, 2 }, MembersOf(root, candidates));
    }

    [Fact]
    public void TakeAPartnerThatOverlapsAMemberByMostOfTheNarrower()
    {
        var root = H; var candidates = HStackWith(S("q", 108.2f, 100.5f, 4.0f, 7.0f));
        Assert.Empty(MembersOf(root, candidates));
    }

    [Fact]
    public void NotTakeAPartnerThatOverlapsAMemberByLessThanHalf()
    {
        var root = H; var candidates = HStackWith(S("q", 109.2f, 100.5f, 4.0f, 7.0f));
        Assert.Equal(new[] { 0, 2, 3 }, MembersOf(root, candidates));
    }

    [Fact]
    public void HangTheIndexOfAnExponentFromTheExponentAndTheSubscriptFromTheBase()
    {
        var root = S("H", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("\u27e8xy\u27e9,f", 107.0f, 96.0f, 21.5f, 5.0f),
            S("Z", 107.8f, 104.2f, 4.7f, 7.0f),
            S("2", 112.5f, 103.6f, 3.4f, 5.0f),
        };
        Assert.Equal(new[] { -1, -1, 1 }, ParentsOf(root, members));
        Assert.Equal(new[] { 0, 1, 2 }, ReadingOrder(root, members));
    }

    [Fact]
    public void ReadTheSubscriptOfTheBaseBeforeItsExponentAndThatExponentsIndex()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("n", 107.0f, 104.3f, 3.2f, 6.0f),
            S("\u00fe", 107.0f, 95.0f, 4.6f, 5.4f),
            S("x", 110.2f, 103.0f, 2.4f, 5.0f),
        };
        Assert.Equal(new[] { -1, -1, 0 }, ParentsOf(root, members));
        Assert.Equal(new[] { 1, 0, 2 }, ReadingOrder(root, members));
    }

    [Fact]
    public void HangAScriptFromTheNearestEndingLargerMember()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("a", 106.8f, 104.3f, 3.2f, 6.0f),
            S("b", 107.0f, 104.3f, 3.2f, 6.0f),
            S("x", 110.2f, 103.0f, 2.4f, 5.0f),
        };
        Assert.Equal(new[] { -1, -1, 1 }, ParentsOf(root, members));
    }

    [Fact]
    public void NotHangAScriptThatStartsAtTheSameXAsALargerMember()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[] { S("n", 107.0f, 104.3f, 0.5f, 6.0f), S("x", 107.0f, 103.0f, 2.4f, 5.0f) };
        Assert.Equal(new[] { -1, -1 }, ParentsOf(root, members));
    }

    [Fact]
    public void HangAScriptFromTheNearerParentNotTheOneItOverlapsMore()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("a", 104.0f, 104.3f, 6.9f, 6.0f),
            S("b", 105.0f, 104.3f, 4.7f, 6.0f),
            S("x", 110.0f, 103.0f, 2.4f, 4.0f),
        };
        Assert.Equal(new[] { -1, -1, 1 }, ParentsOf(root, members));
    }

    [Fact]
    public void ReadRaisedFirstWhenBothOrdersFuseOnePair()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("A", 107.0f, 104.3f, 3.0f, 6.0f),
            S("B", 107.5f, 96.0f, 3.0f, 6.0f),
            S("a", 110.0f, 102.0f, 2.0f, 4.0f),
            S("b", 110.5f, 98.0f, 2.0f, 4.0f),
        };
        Assert.Equal(new[] { -1, -1, 0, 1 }, ParentsOf(root, members));
        Assert.Equal(new[] { 0, 2, 1, 3 }, ReadingOrder(root, members));
    }

    [Fact]
    public void ReadLoweredFirstWhenChildrenHangFromBothSidesAndNothingFuses()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("A", 107.0f, 104.3f, 3.0f, 6.0f),
            S("B", 107.5f, 96.0f, 3.0f, 6.0f),
            S("a", 110.0f, 104.8f, 2.0f, 4.0f),
            S("b", 110.5f, 95.2f, 2.0f, 4.0f),
        };
        Assert.Equal(new[] { -1, -1, 0, 1 }, ParentsOf(root, members));
        Assert.Equal(new[] { 1, 3, 0, 2 }, ReadingOrder(root, members));
    }

    [Fact]
    public void CountAChildLevelWithItsParentAsLowered()
    {
        var root = S("R", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("A", 107.0f, 104.3f, 3.0f, 6.0f),
            S("B", 107.5f, 96.0f, 3.0f, 6.0f),
            S("c", 110.0f, 104.3f, 2.0f, 4.0f),
        };
        Assert.Equal(new[] { -1, -1, 0 }, ParentsOf(root, members));
        Assert.Equal(new[] { 1, 0, 2 }, ReadingOrder(root, members));
    }

    [Fact]
    public void KeepThePlusOfALoweredSubscriptApartFromTheExponentOfTheBase()
    {
        var root = S("\u03b3", 100.0f, 100.0f, 7.0f, 10.0f);
        var members = new[]
        {
            S("j", 107.0f, 104.3f, 3.0f, 6.0f),
            S("K", 107.2f, 96.0f, 4.6f, 6.0f),
            S("+", 111.9f, 97.5f, 3.0f, 4.2f),
        };
        Assert.Equal(new[] { -1, -1, 1 }, ParentsOf(root, members));
        Assert.Equal(new[] { 0, 1, 2 }, ReadingOrder(root, members));
    }
}
