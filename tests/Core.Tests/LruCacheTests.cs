using System;
using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-200 — the bounded map behind the probe's in-memory caches: at most N entries, the least recently used going first.</summary>
public sealed class LruCacheTests
{
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void Past_its_capacity_the_oldest_entry_goes()
    {
        var cache = new LruCache<int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("c", 3);

        cache.Count.Should().Be(2);
        cache.TryGetValue("a", out _).Should().BeFalse();
        cache.TryGetValue("b", out var b).Should().BeTrue();
        cache.TryGetValue("c", out var c).Should().BeTrue();
        (b, c).Should().Be((2, 3));
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void A_hit_makes_the_entry_the_newest()
    {
        var cache = new LruCache<int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);

        cache.TryGetValue("a", out _).Should().BeTrue();
        cache.Set("c", 3);

        cache.TryGetValue("a", out _).Should().BeTrue("it was used after b");
        cache.TryGetValue("b", out _).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void Setting_a_key_again_replaces_it_without_growing_and_makes_it_the_newest()
    {
        var cache = new LruCache<int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("a", 10);
        cache.Set("c", 3);

        cache.Count.Should().Be(2);
        cache.TryGetValue("a", out var a).Should().BeTrue();
        a.Should().Be(10);
        cache.TryGetValue("b", out _).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void Keys_are_compared_by_their_exact_spelling()
    {
        var cache = new LruCache<int>(4);
        cache.Set("A", 1);

        cache.TryGetValue("a", out _).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_capacity_below_one_is_refused(int capacity)
    {
        var make = () => new LruCache<int>(capacity);

        make.Should().Throw<ArgumentOutOfRangeException>();
    }
}
