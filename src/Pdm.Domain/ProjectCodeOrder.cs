#nullable enable

using System;
using System.Collections.Generic;

namespace Upton.Pdm.Domain;

public sealed class ProjectCodeOrder : IComparer<string>
{
    public static ProjectCodeOrder Ascending { get; } = new(descending: false);
    public static ProjectCodeOrder Descending { get; } = new(descending: true);

    private readonly bool descending;

    private ProjectCodeOrder(bool descending) => this.descending = descending;

    public int Compare(string? left, string? right)
    {
        if (descending) (left, right) = (right, left);
        left ??= string.Empty;
        right ??= string.Empty;
        var leftIndex = 0;
        var rightIndex = 0;
        while (leftIndex < left.Length && rightIndex < right.Length)
        {
            if (IsDigit(left[leftIndex]) && IsDigit(right[rightIndex]))
            {
                var leftEnd = DigitEnd(left, leftIndex);
                var rightEnd = DigitEnd(right, rightIndex);
                while (leftIndex < leftEnd && left[leftIndex] == '0') leftIndex++;
                while (rightIndex < rightEnd && right[rightIndex] == '0') rightIndex++;
                var digits = leftEnd - leftIndex;
                var size = digits.CompareTo(rightEnd - rightIndex);
                if (size != 0) return size;
                var value = string.CompareOrdinal(left, leftIndex, right, rightIndex, digits);
                if (value != 0) return value;
                leftIndex = leftEnd;
                rightIndex = rightEnd;
                continue;
            }
            var character = char.ToUpperInvariant(left[leftIndex++]).CompareTo(char.ToUpperInvariant(right[rightIndex++]));
            if (character != 0) return character;
        }
        return (left.Length - leftIndex).CompareTo(right.Length - rightIndex);
    }

    private static bool IsDigit(char value) => value >= '0' && value <= '9';

    private static int DigitEnd(string value, int index)
    {
        do { index++; } while (index < value.Length && IsDigit(value[index]));
        return index;
    }
}
