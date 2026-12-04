using System.Text;

namespace FlashProgrammer.Core.Programmers;

public static class NorRangeCheckReport
{
    /// <summary>Formats a bounded report; reference metadata is optional for document verification.</summary>
    public static string Format(NorReadPlan plan, NorRangeCheckResult result,
        long? referenceOffset = null, string? referenceSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(result);

        var report = new StringBuilder();
        long lastAddress = checked(plan.Address + plan.Length - 1);
        report.AppendLine($"Range: 0x{plan.Address:X8}-0x{lastAddress:X8} ({plan.Length:N0} bytes)");
        report.AppendLine($"Checked: {result.BytesChecked:N0}/{result.RequestedBytes:N0} bytes ({(result.IsComplete ? "complete" : "incomplete")})");
        if (!result.IsComplete)
            report.AppendLine("Difference count applies only to the checked prefix.");
        report.AppendLine($"Differences observed: {result.DifferenceCount:N0} (detail cap: {NorRangeCheckResult.DetailLimit})");
        if (referenceOffset.HasValue || referenceSha256 is not null)
            report.AppendLine($"Reference: offset {(referenceOffset.HasValue ? $"0x{referenceOffset.Value:X}" : "(not supplied)" )}; SHA-256 {referenceSha256 ?? "(not supplied)"}");

        int detailCount = Math.Min(result.Details.Count, NorRangeCheckResult.DetailLimit);
        for (int i = 0; i < detailCount; i++)
        {
            NorRangeCheckDifference difference = result.Details[i];
            report.AppendLine($"Difference 0x{difference.Address:X8}: expected 0x{difference.Expected:X2}, actual 0x{difference.Actual:X2}");
        }

        long omitted = result.OmittedDifferenceCount;
        if (omitted > 0)
            report.AppendLine($"Omitted {omitted:N0} additional difference details (cap {NorRangeCheckResult.DetailLimit}).");
        return report.ToString();
    }
}
