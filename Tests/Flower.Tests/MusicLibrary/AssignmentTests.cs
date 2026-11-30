using System;
using System.Collections.Generic;
using System.Linq;

using Flower.Services;

namespace Flower.Tests.MusicLibrary;

public class AssignmentTests
{
    // Against every pairing there is.
    [Fact]
    public void It_is_never_beaten()
    {
        var random = new Random(7);
        for (var round = 0; round < 300; round++)
        {
            var scores = new double[random.Next(1, 6), random.Next(1, 6)];
            for (var r = 0; r < scores.GetLength(0); r++)
            {
                for (var c = 0; c < scores.GetLength(1); c++)
                    scores[r, c] = random.Next(0, 3) == 0 ? 0 : random.Next(100);
            }

            var best = Assignment.Best(scores);

            var taken = best.Where(c => c != null).ToList();
            Assert.Equal(taken.Count, taken.Distinct().Count());
            Assert.Equal(Most(scores, 0, []), best.Select((c, r) => c is { } at ? scores[r, at] : 0).Sum(), 6);
        }
    }

    private static double Most(double[,] scores, int row, HashSet<int> taken)
    {
        if (row == scores.GetLength(0))
            return 0;

        var most = Most(scores, row + 1, taken);
        for (var c = 0; c < scores.GetLength(1); c++)
        {
            if (!taken.Add(c))
                continue;
            most = Math.Max(most, scores[row, c] + Most(scores, row + 1, taken));
            taken.Remove(c);
        }

        return most;
    }
}
