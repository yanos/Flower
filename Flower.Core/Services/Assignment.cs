using System;
using System.Linq;

namespace Flower.Services;

// The pairing of rows with columns, each used at most once, whose scores add
// up to the most (the Hungarian algorithm). Scores are zero or more.
public static class Assignment
{
    public static int?[] Best(double[,] scores)
    {
        var (rows, columns) = (scores.GetLength(0), scores.GetLength(1));
        var size = Math.Max(rows, columns);
        double Cost(int row, int column) => row < rows && column < columns ? -scores[row, column] : 0;

        // 1-based, column 0 standing for "none yet", as the algorithm is usually written.
        var rowOffsets = new double[size + 1];
        var columnOffsets = new double[size + 1];
        var rowOf = new int[size + 1];
        var cameFrom = new int[size + 1];
        for (var row = 1; row <= size; row++)
        {
            rowOf[0] = row;
            var column = 0;
            var slack = Enumerable.Repeat(double.PositiveInfinity, size + 1).ToArray();
            var visited = new bool[size + 1];
            do
            {
                visited[column] = true;
                var (least, next) = (double.PositiveInfinity, 0);
                for (var c = 1; c <= size; c++)
                {
                    if (visited[c])
                        continue;
                    var reduced = Cost(rowOf[column] - 1, c - 1) - rowOffsets[rowOf[column]] - columnOffsets[c];
                    if (reduced < slack[c])
                        (slack[c], cameFrom[c]) = (reduced, column);
                    if (slack[c] < least)
                        (least, next) = (slack[c], c);
                }

                for (var c = 0; c <= size; c++)
                {
                    if (visited[c])
                    {
                        rowOffsets[rowOf[c]] += least;
                        columnOffsets[c] -= least;
                    }
                    else
                    {
                        slack[c] -= least;
                    }
                }

                column = next;
            }
            while (rowOf[column] != 0);

            for (; column != 0; column = cameFrom[column])
                rowOf[column] = rowOf[cameFrom[column]];
        }

        var best = new int?[rows];
        for (var c = 1; c <= columns; c++)
        {
            if (rowOf[c] >= 1 && rowOf[c] <= rows)
                best[rowOf[c] - 1] = c - 1;
        }

        return best;
    }
}
