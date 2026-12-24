using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using UASU_VoucherApprovals.Data;
using UASU_VoucherApprovals.Models;
using UASU_VoucherApprovals.Pages.Reports;

namespace UASU_VoucherApprovals.Services;

// Stored Form R serials (SQL/042) and the Form V (Aggregated) cash book
// built on them.
//
// Every expense payment is cut into "pieces" once, here, and both the
// serial pages and Form V (Aggregated) read the same pieces, so a Form R's
// total and its cash book line can't disagree:
//   - a payment funded by a withdrawal goes to that withdrawal's Form R,
//     attributed by WithdrawalBreakdownModel.AttributeVouchers exactly as
//     the Form R page does; any part no withdrawal funded is a loose line;
//   - bank/M-PESA charges on a withdrawal's payments go on its Form R
//     (the Form R page shows them as their own particulars line);
//   - a payment with no withdrawal goes to the live Form R that lists it,
//     or else waits with the other direct payments of its date.
// The pieces add up to exactly what the detailed Form V pays out, which
// GetAggregatedCashBookAsync checks date by date.
public interface IFormRSerialService
{
    Task<FormRWorkbook> BuildWorkbookAsync();
    Task<IReadOnlyList<string>> IssueAsync(IReadOnlyList<string> groupKeys, string officialId);
    Task VoidAsync(string formRNo, string officialId, string reason);
    Task<IEnumerable<WithdrawalPaymentVoucherRow>> GetPaymentVouchersAsync(IEnumerable<string> paymentIds);
    Task<AggregatedCashBook> GetAggregatedCashBookAsync(int? year);
}

public class FormRSerialService : IFormRSerialService
{
    private const string ChargesCategory = "Bank/M-PESA Transaction Charges";

    private readonly IDbConnectionFactory _db;
    private readonly IBankingService _bankingService;
    private readonly IReportService _reportService;

    public FormRSerialService(IDbConnectionFactory db, IBankingService bankingService, IReportService reportService)
    {
        _db = db;
        _bankingService = bankingService;
        _reportService = reportService;
    }

    // ------------------------------------------------------------------
    // Pieces
    // ------------------------------------------------------------------

    // One slice of money paid out. GroupKey null = not on any Form R
    // (a loose line in Form V (Aggregated), grouped by date and Category).
    private record Piece(string? GroupKey, DateTime Date, string Category, string? VoucherId, string? PaymentId, decimal Amount, bool IsCash);

    private class ExpenseAllocationRow
    {
        public string Payment_ID { get; set; } = "";
        public DateTime Payment_Date { get; set; }
        public string Payment_Mode { get; set; } = "";
        public string Voucher_ID { get; set; } = "";
        public decimal Allocated_Amount { get; set; }
        public string Category_Name { get; set; } = "";
        public bool IsWithdrawalLinked { get; set; }
    }

    private class ChargeRow
    {
        public string Charge_ID { get; set; } = "";
        public string Charge_Type { get; set; } = "";
        public decimal Charge_Amount { get; set; }
        public string? Withdrawal_ID { get; set; }
        public string Payment_ID { get; set; } = "";
        public DateTime Payment_Date { get; set; }
        public bool IsWithdrawalLinked { get; set; }
    }

    private async Task<(FormRWorkbook Workbook, List<Piece> Pieces)> BuildAsync()
    {
        using var conn = _db.CreateConnection();

        var serials = (await conn.QueryAsync<FormRSerialRow>(@"
            SELECT s.*, io.FullName AS IssuedByName, vo.FullName AS VoidedByName
            FROM FormR_Serials s
            LEFT JOIN Ref_Officials io ON io.OfficialID = s.Issued_By
            LEFT JOIN Ref_Officials vo ON vo.OfficialID = s.Voided_By
            ORDER BY s.Serial_Year, s.Serial_Seq;")).ToList();

        var serialPayments = (await conn.QueryAsync<(string FormR_No, string Payment_ID)>(
            "SELECT FormR_No, Payment_ID FROM FormR_Payments;")).ToList();

        var allocations = (await conn.QueryAsync<ExpenseAllocationRow>(@"
            SELECT p.Payment_ID, p.Payment_Date, p.Payment_Mode, v.Voucher_ID, pa.Allocated_Amount,
                   ISNULL(NULLIF(LTRIM(RTRIM(bc.Category_Name)), ''), 'Uncategorized') AS Category_Name,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM WithdrawalPayments wp WHERE wp.Payment_ID = p.Payment_ID)
                             THEN 1 ELSE 0 END AS BIT) AS IsWithdrawalLinked
            FROM Vouchers v
            INNER JOIN PaymentAllocations pa ON pa.Voucher_ID = v.Voucher_ID
            INNER JOIN Payments p ON p.Payment_ID = pa.Payment_ID
            LEFT JOIN Ref_BudgetCodes bc ON bc.Budget_ID = v.Budget_Link
            WHERE v.Transaction_Type = 'Expense';")).ToList();

        var charges = (await conn.QueryAsync<ChargeRow>(@"
            SELECT pc.Charge_ID, pc.Charge_Type, pc.Charge_Amount, pc.Withdrawal_ID, p.Payment_ID, p.Payment_Date,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM WithdrawalPayments wp WHERE wp.Payment_ID = pc.Payment_ID)
                             THEN 1 ELSE 0 END AS BIT) AS IsWithdrawalLinked
            FROM PaymentCharges pc
            INNER JOIN Payments p ON p.Payment_ID = pc.Payment_ID;")).ToList();

        var withdrawals = (await _bankingService.GetWithdrawalsAsync()).ToList();
        var wPayments = (await _bankingService.GetWithdrawalPaymentsAsync()).ToList();
        var links = (await _bankingService.GetWithdrawalPaymentLinksAsync()).ToList();
        var wVouchers = (await _bankingService.GetWithdrawalPaymentVouchersAsync()).ToList();
        var (attributed, unattributed) = WithdrawalBreakdownModel.AttributeVouchers(wPayments, links, wVouchers);

        var liveSerialByWithdrawal = serials.Where(s => s.IsLive && s.Withdrawal_ID is not null)
            .ToDictionary(s => s.Withdrawal_ID!);
        var liveSerialByPayment = serialPayments
            .Join(serials.Where(s => s.IsLive), sp => sp.FormR_No, s => s.FormR_No, (sp, s) => (sp.Payment_ID, s))
            .ToDictionary(x => x.Payment_ID, x => x.s);

        var pieces = new List<Piece>();

        // Withdrawal-funded payments.
        foreach (var byPayment in allocations.Where(a => a.IsWithdrawalLinked).GroupBy(a => a.Payment_ID))
        {
            var paymentId = byPayment.Key;
            var date = byPayment.First().Payment_Date;
            var paymentTotal = byPayment.Sum(a => a.Allocated_Amount);
            var paymentCategories = byPayment.Select(a => a.Category_Name).Distinct().ToList();
            decimal assigned = 0;

            foreach (var link in links.Where(l => l.Payment_ID == paymentId).GroupBy(l => l.Withdrawal_ID))
            {
                var key = FormRGroup.WithdrawalPrefix + link.Key;
                if (unattributed.Contains(paymentId))
                {
                    var share = link.Sum(l => l.Allocated_Amount);
                    var category = paymentCategories.Count == 1 ? paymentCategories[0] : "Mixed (split payment)";
                    pieces.Add(new Piece(key, date, category, null, paymentId, share, true));
                    assigned += share;
                }
                else if (attributed.TryGetValue((link.Key, paymentId), out var rows))
                {
                    foreach (var r in rows)
                    {
                        var category = string.IsNullOrWhiteSpace(r.Category_Name) ? "Uncategorized" : r.Category_Name!.Trim();
                        pieces.Add(new Piece(key, date, category, r.Voucher_ID, paymentId, r.AllocatedFromThisPayment, true));
                        assigned += r.AllocatedFromThisPayment;
                    }
                }
            }

            // Part of the payment no withdrawal funded (e.g. the rest came
            // from an official's advance) - still cash paid out that day.
            var rest = paymentTotal - assigned;
            if (rest != 0)
                pieces.Add(new Piece(null, date, "Paid from cash in hand", null, paymentId, rest, true));
        }

        // Direct payments: on a live Form R, or waiting by date.
        foreach (var a in allocations.Where(a => !a.IsWithdrawalLinked))
        {
            var key = liveSerialByPayment.TryGetValue(a.Payment_ID, out var s)
                ? FormRGroup.SerialPrefix + s.FormR_No
                : FormRGroup.PendingDatePrefix + a.Payment_Date.ToString("yyyy-MM-dd");
            pieces.Add(new Piece(key, a.Payment_Date, a.Category_Name, a.Voucher_ID, a.Payment_ID, a.Allocated_Amount,
                a.Payment_Mode == "Cash"));
        }

        // Payment charges. Cash/bank side follows the detailed cash book:
        // paid in cash when the payment was funded by a withdrawal.
        foreach (var c in charges)
        {
            var onFormR = c.IsWithdrawalLinked && c.Withdrawal_ID is not null;
            pieces.Add(new Piece(onFormR ? FormRGroup.WithdrawalPrefix + c.Withdrawal_ID : null,
                c.Payment_Date, onFormR ? ChargesCategory : c.Charge_Type, null, c.Payment_ID, c.Charge_Amount,
                c.IsWithdrawalLinked));
        }

        // Groups.
        var groups = new Dictionary<string, FormRGroup>();
        FormRGroup GroupFor(string key)
        {
            if (groups.TryGetValue(key, out var g)) return g;
            g = new FormRGroup { Key = key };
            if (key.StartsWith(FormRGroup.WithdrawalPrefix))
            {
                var wid = key[FormRGroup.WithdrawalPrefix.Length..];
                var w = withdrawals.FirstOrDefault(x => x.Withdrawal_ID == wid);
                g.WithdrawalId = wid;
                g.FormDate = w?.Withdrawal_Date ?? DateTime.MinValue;
                g.WithdrawalRemaining = w?.Remaining ?? 0;
                g.Serial = liveSerialByWithdrawal.GetValueOrDefault(wid);
            }
            else if (key.StartsWith(FormRGroup.SerialPrefix))
            {
                g.Serial = serials.First(s => s.FormR_No == key[FormRGroup.SerialPrefix.Length..]);
                g.FormDate = g.Serial.Form_Date;
            }
            else
            {
                g.FormDate = DateTime.Parse(key[FormRGroup.PendingDatePrefix.Length..]);
            }
            groups[key] = g;
            return g;
        }

        foreach (var p in pieces.Where(p => p.GroupKey is not null))
        {
            var g = GroupFor(p.GroupKey!);
            g.Total += p.Amount;
            if (g.FirstPaymentDate is null || p.Date < g.FirstPaymentDate) g.FirstPaymentDate = p.Date;
            g.AmountByCategory[p.Category] = g.AmountByCategory.GetValueOrDefault(p.Category) + p.Amount;
            if (p.VoucherId is not null) g.VoucherIds.Add(p.VoucherId);
            if (p.PaymentId is not null) g.PaymentIds.Add(p.PaymentId);
            if (p.PaymentId is not null && unattributed.Contains(p.PaymentId)) g.HasUnattributedSplit = true;
        }

        // Issued Form Rs whose payments have all gone still show (total 0),
        // so the drift is visible rather than the serial vanishing.
        foreach (var s in serials.Where(s => s.IsLive))
            GroupFor(s.Withdrawal_ID is not null ? FormRGroup.WithdrawalPrefix + s.Withdrawal_ID : FormRGroup.SerialPrefix + s.FormR_No);

        var workbook = new FormRWorkbook
        {
            Groups = groups.Values.OrderBy(g => g.FormDate).ThenBy(g => g.Key).ToList(),
            Serials = serials
        };
        return (workbook, pieces);
    }

    public async Task<FormRWorkbook> BuildWorkbookAsync() => (await BuildAsync()).Workbook;

    // ------------------------------------------------------------------
    // Issue / void
    // ------------------------------------------------------------------

    // Issues serials for the given groups in date order, in one
    // transaction: either all get numbers or none do. Numbers are the
    // next free ones in each Form R's year, read under UPDLOCK/HOLDLOCK so
    // two Treasurers issuing at once can't take the same number;
    // trg_FormR_Serials_Validate re-checks role and gaps.
    public async Task<IReadOnlyList<string>> IssueAsync(IReadOnlyList<string> groupKeys, string officialId)
    {
        var workbook = await BuildWorkbookAsync();
        var toIssue = new List<FormRGroup>();
        foreach (var key in groupKeys.Distinct())
        {
            var g = workbook.Groups.FirstOrDefault(x => x.Key == key)
                ?? throw new InvalidOperationException("That Form R is no longer waiting for a serial. Refresh and try again.");
            if (g.HasLiveSerial)
                throw new InvalidOperationException($"{g.Reference} already has Form R {g.Serial!.FormR_No}.");
            if (g.Total == 0)
                throw new InvalidOperationException($"{g.Reference} has nothing paid on it yet.");
            toIssue.Add(g);
        }
        if (toIssue.Count == 0)
            throw new InvalidOperationException("Nothing is waiting for a Form R serial.");

        using var conn = (SqlConnection)_db.CreateConnection();
        conn.Open();
        using var tx = conn.BeginTransaction();

        var issued = new List<string>();
        foreach (var g in toIssue.OrderBy(g => g.FormDate).ThenBy(g => g.Key))
        {
            var year = g.FormDate.Year;
            var seq = await conn.ExecuteScalarAsync<int>(
                "SELECT ISNULL(MAX(Serial_Seq), 0) + 1 FROM FormR_Serials WITH (UPDLOCK, HOLDLOCK) WHERE Serial_Year = @Year;",
                new { Year = year }, tx);
            var formRNo = $"R-{seq:0000}/{year % 100:00}";

            await conn.ExecuteAsync(@"
                INSERT INTO FormR_Serials (FormR_No, Serial_Year, Serial_Seq, Form_Date, Withdrawal_ID, Total_At_Issue, Issued_By)
                VALUES (@FormR_No, @Year, @Seq, @FormDate, @WithdrawalId, @Total, @IssuedBy);",
                new { FormR_No = formRNo, Year = year, Seq = seq, FormDate = g.FormDate.Date, g.WithdrawalId, g.Total, IssuedBy = officialId }, tx);

            if (!g.IsWithdrawal)
            {
                foreach (var paymentId in g.PaymentIds.OrderBy(x => x))
                    await conn.ExecuteAsync("INSERT INTO FormR_Payments (FormR_No, Payment_ID) VALUES (@FormR_No, @PaymentId);",
                        new { FormR_No = formRNo, PaymentId = paymentId }, tx);
            }
            issued.Add(formRNo);
        }

        tx.Commit();
        return issued;
    }

    public async Task VoidAsync(string formRNo, string officialId, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("Give a reason for voiding the Form R.");

        using var conn = _db.CreateConnection();
        var rows = await conn.ExecuteAsync(@"
            UPDATE FormR_Serials
            SET Voided_Date = GETDATE(), Voided_By = @OfficialId, Void_Reason = @Reason
            WHERE FormR_No = @FormRNo AND Voided_Date IS NULL;",
            new { FormRNo = formRNo, OfficialId = officialId, Reason = reason.Trim() });
        if (rows == 0)
            throw new InvalidOperationException($"Form R {formRNo} isn't live (already voided, or not found).");
    }

    // Voucher lines behind direct (no withdrawal) payments, in the same
    // shape the Form R page already renders for a withdrawal.
    public async Task<IEnumerable<WithdrawalPaymentVoucherRow>> GetPaymentVouchersAsync(IEnumerable<string> paymentIds)
    {
        var ids = paymentIds.Distinct().ToList();
        if (ids.Count == 0) return Enumerable.Empty<WithdrawalPaymentVoucherRow>();

        using var conn = _db.CreateConnection();
        return await conn.QueryAsync<WithdrawalPaymentVoucherRow>(@"
            SELECT pa.Payment_ID, v.Voucher_ID, v.VoucherDate,
                   COALESCE(o.FullName, s.Business_Name, v.Manual_Payee_Name) AS PayeeDisplay,
                   v.[Description], v.Amount AS VoucherAmount,
                   pa.Allocated_Amount AS AllocatedFromThisPayment,
                   bc.Budget_ID, bc.Category_Name, v.Is_Legacy
            FROM PaymentAllocations pa
            INNER JOIN Vouchers v ON v.Voucher_ID = pa.Voucher_ID
            LEFT JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
            LEFT JOIN Ref_Suppliers s ON s.Supplier_ID = v.Supplier_Link
            LEFT JOIN Ref_BudgetCodes bc ON bc.Budget_ID = v.Budget_Link
            WHERE pa.Payment_ID IN @Ids AND v.Transaction_Type = 'Expense'
            ORDER BY pa.Payment_ID, v.VoucherDate;", new { Ids = ids });
    }

    // ------------------------------------------------------------------
    // Form V (Aggregated)
    // ------------------------------------------------------------------

    private class FixedRow : CashBookRow
    {
        public int SourceOrder { get; set; }
    }

    private class IncomeRow
    {
        public string Payment_ID { get; set; } = "";
        public DateTime Payment_Date { get; set; }
        public string Category_Name { get; set; } = "";
        public decimal Allocated_Amount { get; set; }
        public bool IsCash { get; set; }
    }

    public async Task<AggregatedCashBook> GetAggregatedCashBookAsync(int? year)
    {
        var (workbook, pieces) = await BuildAsync();
        var groupsByKey = workbook.Groups.ToDictionary(g => g.Key);

        using var conn = _db.CreateConnection();

        // Lines that don't change: same SQL as the detailed cash book.
        var fixedRows = (await conn.QueryAsync<FixedRow>(@"
            SELECT As_Of_Date AS EntryDate, 'Balance b/f' AS Item, CAST(NULL AS NVARCHAR(40)) AS VoucherOrReceiptNo,
                   Cash_Balance AS ReceivedCash, Bank_Balance AS ReceivedBank, 0 AS PaidCash, 0 AS PaidBank, 0 AS SourceOrder
            FROM OpeningBalance WHERE Id = 1
            UNION ALL
            SELECT Withdrawal_Date, 'Cash Withdrawal', Withdrawal_ID, Amount, 0, 0, Amount, 2
            FROM BankWithdrawals
            UNION ALL
            SELECT Return_Date, 'Unused cash banked (' + Withdrawal_ID + ')', Return_ID, 0, Amount, Amount, 0, 4
            FROM BankWithdrawalReturns
            UNION ALL
            SELECT MAX(Charge_Date), 'Bank charges',
                   CASE WHEN COUNT(*) = 1 THEN MAX(Charge_ID) ELSE CAST(COUNT(*) AS NVARCHAR(10)) + ' charges' END,
                   0, 0, 0, SUM(Charge_Amount), 5
            FROM AccountCharges
            WHERE Charge_Type IN ('Account Ledger Fee', 'Excise Charges', 'Maintenance Fee')
            GROUP BY YEAR(Charge_Date), MONTH(Charge_Date)
            UNION ALL
            SELECT Charge_Date, Charge_Type, Charge_ID, 0, 0, 0, Charge_Amount, 5
            FROM AccountCharges
            WHERE Charge_Type NOT IN ('Account Ledger Fee', 'Excise Charges', 'Maintenance Fee');")).ToList();

        // Income: one line per receipt, numbered by its Form Q (Payment_ID).
        var income = (await conn.QueryAsync<IncomeRow>(@"
            SELECT p.Payment_ID, p.Payment_Date, ISNULL(NULLIF(LTRIM(RTRIM(bc.Category_Name)), ''), 'Uncategorized') AS Category_Name, pa.Allocated_Amount,
                   CAST(CASE WHEN p.Payment_Mode = 'Cash' OR EXISTS (SELECT 1 FROM WithdrawalPayments wp WHERE wp.Payment_ID = p.Payment_ID)
                             THEN 1 ELSE 0 END AS BIT) AS IsCash
            FROM Vouchers v
            INNER JOIN PaymentAllocations pa ON pa.Voucher_ID = v.Voucher_ID
            INNER JOIN Payments p ON p.Payment_ID = pa.Payment_ID
            LEFT JOIN Ref_BudgetCodes bc ON bc.Budget_ID = v.Budget_Link
            WHERE v.Transaction_Type = 'Income';")).ToList();

        var lines = new List<(CashBookRow Row, int SourceOrder)>();

        foreach (var f in fixedRows)
            lines.Add((f, f.SourceOrder));

        foreach (var receipt in income.GroupBy(i => i.Payment_ID))
        {
            var cats = receipt.GroupBy(i => i.Category_Name).OrderByDescending(c => c.Sum(i => i.Allocated_Amount)).Select(c => c.Key).ToList();
            lines.Add((new CashBookRow
            {
                EntryDate = receipt.First().Payment_Date,
                Item = "Receipt: " + string.Join(", ", cats),
                VoucherOrReceiptNo = receipt.Key,
                SerialNo = receipt.Key,
                SerialIssued = true,
                ReceivedCash = receipt.Where(i => i.IsCash).Sum(i => i.Allocated_Amount),
                ReceivedBank = receipt.Where(i => !i.IsCash).Sum(i => i.Allocated_Amount)
            }, 1));
        }

        // Paid side: one line per Form R per date; loose pieces by date and item.
        foreach (var line in pieces.GroupBy(p => (Key: p.GroupKey ?? "L:" + p.Category, p.Date)))
        {
            var row = new CashBookRow
            {
                EntryDate = line.Key.Date,
                PaidCash = line.Where(p => p.IsCash).Sum(p => p.Amount),
                PaidBank = line.Where(p => !p.IsCash).Sum(p => p.Amount)
            };

            if (line.First().GroupKey is { } key && groupsByKey.TryGetValue(key, out var g))
            {
                var vouchers = line.Select(p => p.VoucherId).Where(v => v is not null).Distinct().Count();
                row.Item = $"Form R: {g.CategorySummary()}" + (vouchers > 0 ? $" ({vouchers} voucher{(vouchers == 1 ? "" : "s")})" : "");
                if (g.HasLiveSerial)
                {
                    row.SerialNo = g.Serial!.FormR_No;
                    row.SerialIssued = true;
                    row.VoucherOrReceiptNo = g.Serial.FormR_No;
                }
                else
                {
                    row.SerialNo = g.WithdrawalId ?? "Direct";
                    row.VoucherOrReceiptNo = g.WithdrawalId;
                }
            }
            else
            {
                row.Item = line.First().Category;
                var count = line.Count();
                row.VoucherOrReceiptNo = count == 1 ? line.First().VoucherId ?? line.First().PaymentId : $"{count} items";
            }
            lines.Add((row, 3));
        }

        var ordered = lines.OrderBy(l => l.Row.EntryDate).ThenBy(l => l.SourceOrder).ThenBy(l => l.Row.SerialNo).Select(l => l.Row).ToList();
        decimal cash = 0, bank = 0;
        foreach (var r in ordered)
        {
            cash += r.ReceivedCash - r.PaidCash;
            bank += r.ReceivedBank - r.PaidBank;
            r.RunningCashBalance = cash;
            r.RunningBankBalance = bank;
        }

        // Proof: compare end-of-day balances with the detailed Form V.
        var detailed = (await _reportService.GetCashBookAsync(null)).ToList();
        var result = new AggregatedCashBook
        {
            DetailedFinalCash = detailed.LastOrDefault()?.RunningCashBalance ?? 0,
            DetailedFinalBank = detailed.LastOrDefault()?.RunningBankBalance ?? 0,
            AggregatedFinalCash = cash,
            AggregatedFinalBank = bank,
            DetailedLineCount = year.HasValue ? detailed.Count(r => r.EntryDate.Year == year.Value) : detailed.Count
        };
        var detailedEod = detailed.GroupBy(r => r.EntryDate.Date).ToDictionary(g => g.Key, g => g.Last());
        var aggregatedEod = ordered.GroupBy(r => r.EntryDate.Date).ToDictionary(g => g.Key, g => g.Last());
        foreach (var date in detailedEod.Keys.Union(aggregatedEod.Keys).OrderBy(d => d))
        {
            var d = detailedEod.GetValueOrDefault(date);
            var a = aggregatedEod.GetValueOrDefault(date);
            if (d is null || a is null || d.RunningCashBalance != a.RunningCashBalance || d.RunningBankBalance != a.RunningBankBalance)
                result.Mismatches.Add((date,
                    (a?.RunningCashBalance ?? 0) - (d?.RunningCashBalance ?? 0),
                    (a?.RunningBankBalance ?? 0) - (d?.RunningBankBalance ?? 0)));
        }

        result.Rows = year.HasValue ? ordered.Where(r => r.EntryDate.Year == year.Value).ToList() : ordered;
        return result;
    }
}
