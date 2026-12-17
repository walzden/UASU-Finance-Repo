namespace UASU_VoucherApprovals.Models;

// One stored Form R serial (SQL/042). Withdrawal_ID is set for a Form R
// that covers a bank withdrawal; NULL for one that covers expense
// payments made with no withdrawal behind them (listed in FormR_Payments).
public class FormRSerialRow
{
    public string FormR_No { get; set; } = string.Empty;
    public int Serial_Year { get; set; }
    public int Serial_Seq { get; set; }
    public DateTime Form_Date { get; set; }
    public string? Withdrawal_ID { get; set; }
    public decimal Total_At_Issue { get; set; }
    public string Issued_By { get; set; } = string.Empty;
    public string? IssuedByName { get; set; }
    public DateTime Issued_Date { get; set; }
    public DateTime? Voided_Date { get; set; }
    public string? Voided_By { get; set; }
    public string? VoidedByName { get; set; }
    public string? Void_Reason { get; set; }

    public bool IsLive => Voided_Date is null;
}

// What one Form R covers, worked out from the live data: a withdrawal,
// an issued Form R for direct payments, or the direct (no withdrawal)
// expense payments of one date that are still waiting for a serial.
public class FormRGroup
{
    public const string WithdrawalPrefix = "W:";
    public const string SerialPrefix = "S:";
    public const string PendingDatePrefix = "D:";

    public string Key { get; set; } = string.Empty;
    public string? WithdrawalId { get; set; }
    public DateTime FormDate { get; set; }
    public FormRSerialRow? Serial { get; set; }

    public HashSet<string> PaymentIds { get; } = new();
    public HashSet<string> VoucherIds { get; } = new();
    public Dictionary<string, decimal> AmountByCategory { get; } = new();
    public decimal Total { get; set; }
    public DateTime? FirstPaymentDate { get; set; }

    // A split payment whose voucher amounts couldn't be matched to the
    // withdrawals that funded it - its share here is the withdrawal's
    // link amount rather than specific vouchers (see AttributeVouchers).
    public bool HasUnattributedSplit { get; set; }

    // For a withdrawal: cash taken out and not yet spent or charged.
    public decimal WithdrawalRemaining { get; set; }

    public bool IsWithdrawal => WithdrawalId is not null;
    public bool HasLiveSerial => Serial is { IsLive: true };
    public bool TotalChangedSinceIssue => HasLiveSerial && Serial!.Total_At_Issue != Total;

    public string Reference => WithdrawalId
        ?? (Serial is not null ? "Direct payments" : $"Direct payments of {FormDate:dd MMM yyyy}");

    // "Meals, Transport and 2 more" - biggest categories first.
    public string CategorySummary(int show = 2)
    {
        var names = AmountByCategory.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
        if (names.Count <= show) return string.Join(", ", names);
        return string.Join(", ", names.Take(show)) + $" and {names.Count - show} more";
    }
}

// Everything the Form R serial pages need, built in one pass.
public class FormRWorkbook
{
    public List<FormRGroup> Groups { get; set; } = new();
    public List<FormRSerialRow> Serials { get; set; } = new();

    public IEnumerable<FormRGroup> Pending => Groups
        .Where(g => !g.HasLiveSerial && g.Total != 0)
        .OrderBy(g => g.FormDate).ThenBy(g => g.Key);
}

// Form V (Aggregated) plus a check that it agrees with the detailed Form V.
public class AggregatedCashBook
{
    public List<CashBookRow> Rows { get; set; } = new();

    // Dates on which the end-of-day cash or bank balance differs from the
    // detailed cash book. Empty means the two books agree everywhere.
    public List<(DateTime Date, decimal CashDiff, decimal BankDiff)> Mismatches { get; set; } = new();
    public decimal DetailedFinalCash { get; set; }
    public decimal DetailedFinalBank { get; set; }
    public decimal AggregatedFinalCash { get; set; }
    public decimal AggregatedFinalBank { get; set; }
    public int DetailedLineCount { get; set; }
}
