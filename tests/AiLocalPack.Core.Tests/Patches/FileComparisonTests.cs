using System.Text;
using AiLocalPack.Core.Patches;

namespace AiLocalPack.Core.Tests.Patches;

/// <summary>Where a published translation changed a game file (decided 2026-12-31).</summary>
public sealed class FileComparisonTests
{
    private static byte[] Noise(int length, int seed = 7)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    [Fact]
    public void Equal_files_have_no_changes()
    {
        // Arrange
        var data = Noise(1000);

        // Act
        var result = FileComparison.Compare(data, data, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        (result.Changes.Count, result.Complete).Should().Be((0, true));
    }

    [Fact]
    public void A_text_that_grew_is_one_change_and_the_rest_lines_up()
    {
        // Arrange
        var (head, middle, tail) = (Noise(300, 1), Noise(300, 2), Noise(300, 3));
        var original = Join(head, "New Game"u8.ToArray(), middle, "Quit"u8.ToArray(), tail);
        var changed = Join(head, Encoding.UTF8.GetBytes("Новая игра"), middle, Encoding.UTF8.GetBytes("Выход"), tail);

        // Act
        var result = FileComparison.Compare(original, changed, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        result.Changes.Should().Equal(new FileChange(300, 8, 300, 19), new FileChange(608, 4, 619, 10));
    }

    [Fact]
    public void Text_replaced_in_place_between_padding_keeps_its_place()
    {
        // Arrange
        var original = Join(new byte[64], "Start"u8.ToArray(), new byte[64], "Stop!"u8.ToArray(), new byte[64]);
        var changed = Join(new byte[64], "Anfan"u8.ToArray(), new byte[64], "Halt!"u8.ToArray(), new byte[64]);

        // Act
        var result = FileComparison.Compare(original, changed, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        result.Changes.Should().OnlyContain(c => c.Offset == c.NewOffset && c.Length == c.NewLength).And.HaveCount(2);
    }

    [Fact]
    public void Added_text_at_the_end_is_a_change_without_original_bytes()
    {
        // Arrange
        var original = Noise(100);

        // Act
        var result = FileComparison.Compare(original, Join(original, "more"u8.ToArray()), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        result.Changes.Should().Equal(new FileChange(100, 0, 100, 4));
    }

    [Fact]
    public void Data_that_never_agrees_again_ends_the_comparison()
    {
        // Arrange
        var original = Noise(200_000, 1);
        var changed = Noise(200_000, 2);

        // Act
        var result = FileComparison.Compare(original, changed, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        (result.Changes.Count, result.Complete).Should().Be((1, false));
    }

    [Fact]
    public void Too_many_changes_end_the_comparison()
    {
        // Arrange
        var original = Join([.. Enumerable.Range(0, 10).SelectMany(i => new[] { Noise(40, i), "AAAA"u8.ToArray() })]);
        var changed = Join([.. Enumerable.Range(0, 10).SelectMany(i => new[] { Noise(40, i), "BBBB"u8.ToArray() })]);

        // Act
        var result = FileComparison.Compare(original, changed, maxChanges: 3, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        (result.Changes.Count, result.Complete).Should().Be((3, false));
    }
}
