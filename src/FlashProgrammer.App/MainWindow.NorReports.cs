using System.IO;
using System.Text;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.App;

public partial class MainWindow
{
    private string? _lastNorReport;

    private void SetNorReport(string? report) => _lastNorReport = report;

    private void RecordNorReport(string operation, ProgrammerConnection session, NorReadPlan plan,
        NorRangeCheckResult result, string outcome, long? referenceOffset = null,
        string? referenceSha256 = null, string? error = null)
    {
        var report = new StringBuilder();
        report.AppendLine($"FlashProgrammer NOR {operation}");
        report.AppendLine($"Outcome: {outcome}");
        report.AppendLine($"Programmer: {session.Device.DisplayName}");
        report.AppendLine($"Identity: {session.Device.Identity}; session: {session.SessionId}");
        report.AppendLine($"Chip key: {plan.ChipKey}; catalog SHA-256: {plan.CatalogSha256}");
        report.AppendLine($"Read command: {(byte)plan.Command:X2}; Mode 0 / MSB first / {plan.ActualClockHz:N0} Hz / CS1 active-low");
        if (error is not null) report.AppendLine("Error: " + error);
        report.Append(NorRangeCheckReport.Format(plan, result, referenceOffset, referenceSha256));
        report.AppendLine(result.BytesChecked == 0 ? "Last successfully compared address: none" :
            $"Last successfully compared address: 0x{checked(plan.Address + result.BytesChecked - 1):X8}");
        if (result.OmittedDifferenceCount > 0)
        {
            string omitted = $"日志省略后续差异：省略 {result.OmittedDifferenceCount:N0} 条明细；已比较范围的差异总数为 {result.DifferenceCount:N0}。";
            report.AppendLine(omitted);
            Log(omitted);
        }
        if (referenceOffset.HasValue)
        {
            report.AppendLine("Reference mapping (chip address -> document file offset):");
            foreach (NorRangeCheckDifference difference in result.Details)
                report.AppendLine($"0x{difference.Address:X8} -> 0x{checked(referenceOffset.Value + difference.Address - plan.Address):X}");
        }
        SetNorReport(report.ToString());
    }

    private void SaveNorReport(string path)
    {
        string report = _lastNorReport ?? throw new InvalidOperationException("尚无 NOR 校验 / 查空报告。");
        // A report must not overwrite a document, backup, or evidence sidecar.
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        writer.Write(report);
        writer.Flush();
        output.Flush(true);
    }

    private async Task CheckNorReportAsync(string directory)
    {
        Check(_lastNorReport is null, "report starts empty");
        var plan = new NorReadPlan("report-check", new string('A', 64), 1024, 0, 300, NorReadCommand.Read03);
        NorRangeCheckResult result = await NorRangeCheck.CheckErasedAsync(plan,
            (_, count, _) => Task.FromResult(new byte[count]));
        string text = "Outcome: completed nonblank scan\n" + NorRangeCheckReport.Format(plan, result);
        SetNorReport(text);
        string path = Path.Combine(directory, "nor-bounded-report.txt");
        SaveNorReport(path);
        Check(File.ReadAllText(path) == text && result.Details.Count == 256 && result.DifferenceCount == 300 &&
            text.Contains("Omitted 44", StringComparison.Ordinal), "report preserves exact count and bounded detail omission");
        bool rejected = false;
        try { SaveNorReport(path); }
        catch (IOException) { rejected = true; }
        Check(rejected && File.ReadAllText(path) == text, "existing report is never overwritten");
        SetNorReport(null);
        Check(_lastNorReport is null, "report can be cleared");
    }
}
