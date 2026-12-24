using Dapper;
using UASU_VoucherApprovals.Data;
using UASU_VoucherApprovals.Models;

namespace UASU_VoucherApprovals.Services;

public interface IBankingService
{
    Task<string> CreateWithdrawalAsync(BankWithdrawalInputModel input);
    Task<IEnumerable<WithdrawalListRow>> GetWithdrawalsAsync();
    Task<IEnumerable<SimpleOption>> GetWithdrawalsWithBalanceAsync();
    Task<IEnumerable<SimpleOption>> GetAllWithdrawalsAsync();

    Task<string> RecordReturnAsync(WithdrawalReturnInputModel input, string recordedByOfficialId);
    Task<IEnumerable<WithdrawalReturnRow>> GetReturnsAsync();
    Task<bool> DeleteReturnAsync(string returnId);
    Task<IEnumerable<WithdrawalPaymentRow>> GetWithdrawalPaymentsAsync();
    Task<IEnumerable<WithdrawalPaymentLinkRow>> GetWithdrawalPaymentLinksAsync();
    Task<IEnumerable<WithdrawalPaymentVoucherRow>> GetWithdrawalPaymentVouchersAsync();

    Task LinkPaymentToWithdrawalAsync(string withdrawalId, string paymentId, decimal amount);

    Task<IEnumerable<SimpleOption>> GetRecentPaymentsAsync();
    Task<IEnumerable<SimpleOption>> GetPaymentsWithUnallocatedBalanceAsync();
    Task<string> CreateChargeAsync(PaymentChargeInputModel input);
    Task<IEnumerable<ChargeablePaymentRow>> GetChargeablePaymentsAsync(string? withdrawalId);
    Task<IEnumerable<SimpleOption>> GetWithdrawalsForChargesAsync(string? keepWithdrawalId = null);
    Task<IReadOnlyList<string>> CreateChargesAsync(string? withdrawalId, string chargeType, string? notes,
        IReadOnlyList<(string PaymentId, decimal Amount)> lines);

    Task<string> CreateAccountChargeAsync(AccountChargeInputModel input);
    Task<IEnumerable<AccountChargeRow>> GetAccountChargesAsync();

    Task AddAllocationAsync(AddAllocationInputModel input);
}

public class BankingService : IBankingService
{
    private readonly IDbConnectionFactory _db;

    public BankingService(IDbConnectionFactory db)
    {
        _db = db;
    }

    // ------------------------------------------------------------------
    // Withdrawals
    // ------------------------------------------------------------------

    public async Task<string> CreateWithdrawalAsync(BankWithdrawalInputModel input)
    {
        using var conn = _db.CreateConnection();

        // Withdrawal_ID is server-generated (DEFAULT expression using
        // BankWithdrawalSeq), so OUTPUT INSERTED.Withdrawal_ID hands the
        // new number straight back rather than re-querying for it.
        const string sql = @"
            INSERT INTO BankWithdrawals (Withdrawal_Date, Amount, Reference_No, Bank_Account, Notes)
            OUTPUT INSERTED.Withdrawal_ID
            VALUES (@Withdrawal_Date, @Amount, @Reference_No, @Bank_Account, @Notes);";

        return await conn.ExecuteScalarAsync<string>(sql, input);
    }

    public async Task<IEnumerable<WithdrawalListRow>> GetWithdrawalsAsync()
    {
        using var conn = _db.CreateConnection();

        // BankReconciliation already does this calculation correctly,
        // including apportioning charges that aren't tied to a specific
        // withdrawal (Withdrawal_ID IS NULL on PaymentCharges) pro-rata
        // across the withdrawals that funded that payment. Reusing it
        // here means this list can never drift out of sync with the
        // reconciliation report - there's exactly one place that knows
        // how to net a withdrawal against both allocations and charges.
        //
        // InFloats is the part of Remaining that's out with a cash float
        // custodian (SQL/032) - shown alongside, not taken off Remaining,
        // since the reports built on this list read Remaining as
        // BankReconciliation's own figure.
        const string sql = @"
            SELECT w.Withdrawal_ID, w.Withdrawal_Date, w.Amount, w.Reference_No, w.Bank_Account, w.Notes,
                   br.TotalAllocated AS Allocated,
                   br.TotalCharges AS Charges,
                   br.TotalReturned AS Returned,
                   br.UnallocatedBalance AS Remaining,
                   ISNULL(fl.InFloats, 0) AS InFloats
            FROM BankWithdrawals w
            INNER JOIN BankReconciliation br ON br.Withdrawal_ID = w.Withdrawal_ID
            LEFT JOIN (
                SELECT Withdrawal_ID, SUM(BookOutstanding) AS InFloats
                FROM fn_CashFloatPosition('9999-12-31')
                WHERE Withdrawal_ID IS NOT NULL
                GROUP BY Withdrawal_ID
            ) fl ON fl.Withdrawal_ID = w.Withdrawal_ID
            ORDER BY w.Withdrawal_Date DESC;";

        return await conn.QueryAsync<WithdrawalListRow>(sql);
    }

    public async Task<IEnumerable<SimpleOption>> GetWithdrawalsWithBalanceAsync()
    {
        using var conn = _db.CreateConnection();

        // Same fix as GetWithdrawalsAsync above: a withdrawal with money
        // still owed to bank/M-PESA charges isn't actually available to
        // fund a new payment, even if WithdrawalPayments alone would
        // suggest otherwise.
        //
        // Cash handed out in a cash float (SQL/032) isn't free either:
        // it's with the custodian until settled or returned, so it comes
        // off what's offered here too.
        const string sql = @"
            SELECT br.Withdrawal_ID AS Id,
                   br.Withdrawal_ID + ' - ' + FORMAT(br.Withdrawal_Date,'yyyy-MM-dd')
                   + ' - Sh.' + FORMAT(br.UnallocatedBalance - ISNULL(fl.InFloats, 0),'N2') + ' remaining' AS Label
            FROM BankReconciliation br
            LEFT JOIN (
                SELECT Withdrawal_ID, SUM(BookOutstanding) AS InFloats
                FROM fn_CashFloatPosition('9999-12-31')
                WHERE Withdrawal_ID IS NOT NULL
                GROUP BY Withdrawal_ID
            ) fl ON fl.Withdrawal_ID = br.Withdrawal_ID
            WHERE br.UnallocatedBalance - ISNULL(fl.InFloats, 0) > 0
            ORDER BY br.Withdrawal_Date DESC;";

        return await conn.QueryAsync<SimpleOption>(sql);
    }

    // ------------------------------------------------------------------
    // Unused withdrawn cash deposited back into the bank (SQL/044)
    // ------------------------------------------------------------------

    // trg_BankWithdrawalReturns_Validate refuses a deposit dated before
    // its withdrawal, in the future or in a certified month, and one
    // larger than what the withdrawal still has free (not paid out,
    // charged, already deposited or out in a cash float).
    //
    // The same rules are checked here first, for a plain message and so a
    // refused deposit doesn't use up an RTB number (the trigger fires
    // after the sequence has handed one out).
    public async Task<string> RecordReturnAsync(WithdrawalReturnInputModel input, string recordedByOfficialId)
    {
        using var conn = _db.CreateConnection();

        var date = input.Return_Date.Date;
        if (date > DateTime.Today)
            throw new InvalidOperationException($"The deposit date ({date:d MMM yyyy}) is in the future.");

        var w = await conn.QuerySingleOrDefaultAsync<(DateTime Withdrawal_Date, decimal Free)?>(@"
            SELECT w.Withdrawal_Date, br.UnallocatedBalance - ISNULL(fl.InFloats, 0) AS Free
            FROM BankWithdrawals w
            INNER JOIN BankReconciliation br ON br.Withdrawal_ID = w.Withdrawal_ID
            LEFT JOIN (
                SELECT Withdrawal_ID, SUM(BookOutstanding) AS InFloats
                FROM fn_CashFloatPosition('9999-12-31')
                WHERE Withdrawal_ID IS NOT NULL
                GROUP BY Withdrawal_ID
            ) fl ON fl.Withdrawal_ID = w.Withdrawal_ID
            WHERE w.Withdrawal_ID = @Id;", new { Id = input.Withdrawal_ID });
        if (w is null)
            throw new InvalidOperationException($"Withdrawal {input.Withdrawal_ID} was not found.");
        if (date < w.Value.Withdrawal_Date.Date)
            throw new InvalidOperationException(
                $"The deposit date ({date:d MMM yyyy}) is before {input.Withdrawal_ID} was withdrawn ({w.Value.Withdrawal_Date:d MMM yyyy}).");
        if (input.Amount > w.Value.Free)
            throw new InvalidOperationException(
                $"{input.Withdrawal_ID} has only Sh.{Math.Max(w.Value.Free, 0):N2} of unused cash left to bank (not paid out, charged, already banked or out in a cash float). " +
                "Record any float cash as a float return first.");

        var latest = await conn.QuerySingleOrDefaultAsync<(int Year, int Month)?>(@"
            SELECT TOP 1 Period_Year, Period_Month FROM MonthlyCertifications
            ORDER BY Period_Year DESC, Period_Month DESC;");
        if (latest is { } c && (date.Year < c.Year || (date.Year == c.Year && date.Month <= c.Month)))
        {
            var certified = new DateTime(c.Year, c.Month, 1);
            throw new InvalidOperationException(
                $"{certified:MMMM yyyy} has already been certified, so a deposit can't be dated {date:d MMM yyyy} - it would change certified figures. " +
                $"Date it {certified.AddMonths(1):d MMM yyyy} or later, and explain the late entry in that month's certification notes.");
        }

        // BankWithdrawalReturns has a trigger, so OUTPUT must go INTO a
        // table variable rather than straight back to the client.
        const string sql = @"
            DECLARE @Inserted TABLE (Return_ID NVARCHAR(20));
            INSERT INTO BankWithdrawalReturns (Withdrawal_ID, Return_Date, Amount, Reference_No, Notes, Recorded_By)
            OUTPUT INSERTED.Return_ID INTO @Inserted
            VALUES (@Withdrawal_ID, @Return_Date, @Amount, @Reference_No, @Notes, @RecordedBy);
            SELECT Return_ID FROM @Inserted;";

        return await conn.ExecuteScalarAsync<string>(sql, new
        {
            input.Withdrawal_ID,
            Return_Date = date,
            input.Amount,
            Reference_No = string.IsNullOrWhiteSpace(input.Reference_No) ? null : input.Reference_No.Trim(),
            Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim(),
            RecordedBy = recordedByOfficialId
        }) ?? string.Empty;
    }

    public async Task<IEnumerable<WithdrawalReturnRow>> GetReturnsAsync()
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            SELECT r.Return_ID, r.Withdrawal_ID, r.Return_Date, r.Amount, r.Reference_No, r.Notes,
                   o.FullName AS RecordedByName
            FROM BankWithdrawalReturns r
            LEFT JOIN Ref_Officials o ON o.OfficialID = r.Recorded_By
            ORDER BY r.Return_Date DESC, r.Return_ID DESC;";

        return await conn.QueryAsync<WithdrawalReturnRow>(sql);
    }

    // Only for a deposit entered by mistake; the trigger refuses one
    // dated in a certified month.
    public async Task<bool> DeleteReturnAsync(string returnId)
    {
        using var conn = _db.CreateConnection();
        var rows = await conn.ExecuteAsync(
            "DELETE FROM BankWithdrawalReturns WHERE Return_ID = @Id;", new { Id = returnId });
        return rows > 0;
    }

    public async Task<IEnumerable<SimpleOption>> GetAllWithdrawalsAsync()
    {
        using var conn = _db.CreateConnection();

        // Unlike GetWithdrawalsWithBalanceAsync above, this is NOT
        // filtered to remaining balance > 0 - a charge can validly
        // reference a withdrawal that's already fully allocated to
        // payments, since the trigger only checks that WithdrawalPayments
        // links this withdrawal to this payment, not whether money is
        // left over.
        const string sql = @"
            SELECT Withdrawal_ID AS Id,
                   Withdrawal_ID + ' - ' + FORMAT(Withdrawal_Date,'yyyy-MM-dd') AS Label
            FROM BankWithdrawals
            ORDER BY Withdrawal_Date DESC;";

        return await conn.QueryAsync<SimpleOption>(sql);
    }

    // Every payment that's been funded (in whole or in part) from any
    // withdrawal, flat - the page groups these by Withdrawal_ID itself.
    // WithdrawalPayments can hold more than one row for the same
    // (Withdrawal_ID, Payment_ID) pair - cash gets linked to a payment
    // in increments, not necessarily as one consolidated row - so this
    // SUMs Allocated_Amount per pair rather than returning one row per
    // link. WithdrawalCount uses COUNT(DISTINCT ...) for the same
    // reason: multiple increments from the *same* withdrawal must not
    // be counted as if the payment were split across several different
    // withdrawals.
    public async Task<IEnumerable<WithdrawalPaymentRow>> GetWithdrawalPaymentsAsync()
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            SELECT wp.Withdrawal_ID, p.Payment_ID, p.Payment_Date, p.Payment_Mode, p.[Description],
                   SUM(wp.Allocated_Amount) AS FundedFromThisWithdrawal,
                   p.Amount_Paid,
                   (SELECT COUNT(DISTINCT wp2.Withdrawal_ID) FROM WithdrawalPayments wp2 WHERE wp2.Payment_ID = p.Payment_ID) AS WithdrawalCount
            FROM WithdrawalPayments wp
            INNER JOIN Payments p ON p.Payment_ID = wp.Payment_ID
            GROUP BY wp.Withdrawal_ID, p.Payment_ID, p.Payment_Date, p.Payment_Mode, p.[Description], p.Amount_Paid
            ORDER BY wp.Withdrawal_ID, p.Payment_Date;";

        return await conn.QueryAsync<WithdrawalPaymentRow>(sql);
    }

    // Raw WithdrawalPayments rows, ungrouped - the page uses this to
    // attribute individual vouchers to the specific withdrawal that
    // funded them (by matching amounts against PaymentAllocations),
    // which GetWithdrawalPaymentsAsync's SUMmed rows can't support.
    public async Task<IEnumerable<WithdrawalPaymentLinkRow>> GetWithdrawalPaymentLinksAsync()
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            SELECT Withdrawal_ID, Payment_ID, Allocated_Amount
            FROM WithdrawalPayments
            ORDER BY Payment_ID, Withdrawal_ID;";

        return await conn.QueryAsync<WithdrawalPaymentLinkRow>(sql);
    }

    // Every voucher allocated against a payment that's linked to at
    // least one withdrawal - scoped this way (rather than pulling every
    // PaymentAllocations row) since a payment made straight from a
    // bank transfer with no withdrawal behind it has nothing to show
    // on the withdrawal breakdown report.
    public async Task<IEnumerable<WithdrawalPaymentVoucherRow>> GetWithdrawalPaymentVouchersAsync()
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            SELECT pa.Payment_ID, v.Voucher_ID, v.VoucherDate,
                   COALESCE(o.FullName, s.Business_Name, v.Manual_Payee_Name) AS PayeeDisplay,
                   v.[Description],
                   v.Amount AS VoucherAmount,
                   pa.Allocated_Amount AS AllocatedFromThisPayment,
                   bc.Budget_ID, bc.Category_Name,
                   v.Is_Legacy
            FROM PaymentAllocations pa
            INNER JOIN Vouchers v ON v.Voucher_ID = pa.Voucher_ID
            LEFT JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
            LEFT JOIN Ref_Suppliers s ON s.Supplier_ID = v.Supplier_Link
            LEFT JOIN Ref_BudgetCodes bc ON bc.Budget_ID = v.Budget_Link
            WHERE EXISTS (SELECT 1 FROM WithdrawalPayments wp WHERE wp.Payment_ID = pa.Payment_ID)
            ORDER BY pa.Payment_ID, v.VoucherDate;";

        return await conn.QueryAsync<WithdrawalPaymentVoucherRow>(sql);
    }

    public async Task LinkPaymentToWithdrawalAsync(string withdrawalId, string paymentId, decimal amount)
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            INSERT INTO WithdrawalPayments (Withdrawal_ID, Payment_ID, Allocated_Amount)
            VALUES (@WithdrawalId, @PaymentId, @Amount);";

        await conn.ExecuteAsync(sql, new { WithdrawalId = withdrawalId, PaymentId = paymentId, Amount = amount });
    }

    // ------------------------------------------------------------------
    // Charges
    // ------------------------------------------------------------------

    public async Task<IEnumerable<SimpleOption>> GetRecentPaymentsAsync()
    {
        using var conn = _db.CreateConnection();

        // Scoped to M-Pesa payments with no charge logged yet - M-Pesa is
        // the mode that actually incurs a per-transaction charge here,
        // and once a payment already has a PaymentCharges row there's
        // nothing left to log against it, so leaving it in the dropdown
        // just invited picking it again by mistake. Also excludes Income
        // payments (e.g. a donor grant received via M-Pesa) - a charge is
        // a deduction against money the union paid OUT, not money it
        // received, same reasoning as excluding Income from
        // PaymentsAwaitingAcknowledgement (SQL/009).
        const string sql = @"
            SELECT TOP 100 p.Payment_ID AS Id,
                   p.Payment_ID + ' - ' + FORMAT(p.Payment_Date,'yyyy-MM-dd') + ' - Sh.' + FORMAT(p.Amount_Paid,'N2') AS Label
            FROM Payments p
            WHERE p.Payment_Mode = 'M-Pesa'
              AND NOT EXISTS (SELECT 1 FROM PaymentCharges pc WHERE pc.Payment_ID = p.Payment_ID)
              AND EXISTS (
                    SELECT 1 FROM PaymentAllocations pa
                    INNER JOIN Vouchers v ON v.Voucher_ID = pa.Voucher_ID
                    WHERE pa.Payment_ID = p.Payment_ID AND v.Transaction_Type = 'Expense'
              )
            ORDER BY p.Payment_Date DESC;";

        return await conn.QueryAsync<SimpleOption>(sql);
    }

    public async Task<IEnumerable<SimpleOption>> GetPaymentsWithUnallocatedBalanceAsync()
    {
        using var conn = _db.CreateConnection();

        // A payment's Amount_Paid is its fixed total; PaymentAllocations
        // is how much of that total has already been assigned to
        // vouchers. Once those two are equal, there's no capacity left
        // to add another voucher to this payment - so it drops out of
        // this list even though it still appears on the Charges page's
        // payment dropdown (a charge doesn't consume allocation
        // capacity, so that one intentionally isn't filtered this way).
        const string sql = @"
            SELECT TOP 100 p.Payment_ID AS Id,
                   p.Payment_ID + ' - ' + FORMAT(p.Payment_Date,'yyyy-MM-dd')
                   + ' - Sh.' + FORMAT(p.Amount_Paid - ISNULL(SUM(pa.Allocated_Amount), 0),'N2') + ' unallocated' AS Label
            FROM Payments p
            LEFT JOIN PaymentAllocations pa ON pa.Payment_ID = p.Payment_ID
            GROUP BY p.Payment_ID, p.Payment_Date, p.Amount_Paid
            HAVING p.Amount_Paid - ISNULL(SUM(pa.Allocated_Amount), 0) > 0
            ORDER BY p.Payment_Date DESC;";

        return await conn.QueryAsync<SimpleOption>(sql);
    }

    public async Task<string> CreateChargeAsync(PaymentChargeInputModel input)
    {
        using var conn = _db.CreateConnection();

        // trg_PaymentCharges_ValidateWithdrawal in the database still
        // enforces the real rule (Withdrawal_ID must actually have
        // funded this Payment_ID via WithdrawalPayments) - this insert
        // can throw a SqlException the calling page should show back
        // to the user rather than a raw constraint error.
        //
        // OUTPUT INSERTED.Charge_ID with no INTO clause isn't allowed on
        // a table with an enabled trigger matching the statement (SQL
        // Server restriction) - trg_PaymentCharges_ValidateWithdrawal is
        // exactly that (AFTER INSERT), so the new Charge_ID has to be
        // captured via a table variable instead, which sidesteps the
        // restriction entirely while the trigger still fires normally.
        const string sql = @"
            DECLARE @Inserted TABLE (Charge_ID NVARCHAR(40));
            INSERT INTO PaymentCharges (Payment_ID, Withdrawal_ID, Charge_Type, Charge_Amount, Notes)
            OUTPUT INSERTED.Charge_ID INTO @Inserted
            VALUES (@Payment_ID, @Withdrawal_ID, @Charge_Type, @Charge_Amount, @Notes);
            SELECT Charge_ID FROM @Inserted;";

        return await conn.ExecuteScalarAsync<string>(sql, input);
    }

    // Same "chargeable" rule as GetRecentPaymentsAsync: an M-Pesa payment
    // for an Expense voucher with no charge logged yet.
    private const string ChargeableWhere = @"
        p.Payment_Mode = 'M-Pesa'
        AND NOT EXISTS (SELECT 1 FROM PaymentCharges pc WHERE pc.Payment_ID = p.Payment_ID)
        AND EXISTS (
              SELECT 1 FROM PaymentAllocations pa
              INNER JOIN Vouchers v ON v.Voucher_ID = pa.Voucher_ID
              WHERE pa.Payment_ID = p.Payment_ID AND v.Transaction_Type = 'Expense')";

    // Chargeable payments funded by one withdrawal - or, with no
    // withdrawal, those not linked to any withdrawal (paid straight from
    // the bank/M-Pesa account). Oldest first, like the M-Pesa statement.
    public async Task<IEnumerable<ChargeablePaymentRow>> GetChargeablePaymentsAsync(string? withdrawalId)
    {
        using var conn = _db.CreateConnection();

        var sql = $@"
            SELECT p.Payment_ID, p.Payment_Date, p.Amount_Paid, p.Reference_No,
                   ISNULL(payee.Name, 'Unknown') AS PayeeDisplay,
                   ISNULL(payee.Vouchers, 0) AS VoucherCount,
                   fee.Charge_Amount AS SuggestedFee
            FROM Payments p
            OUTER APPLY (
                SELECT MIN(COALESCE(o.FullName, s.Business_Name, v.Manual_Payee_Name)) AS Name,
                       COUNT(*) AS Vouchers
                FROM PaymentAllocations pa
                INNER JOIN Vouchers v ON v.Voucher_ID = pa.Voucher_ID
                LEFT JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
                LEFT JOIN Ref_Suppliers s ON s.Supplier_ID = v.Supplier_Link
                WHERE pa.Payment_ID = p.Payment_ID
            ) payee
            OUTER APPLY (
                SELECT TOP 1 pc.Charge_Amount
                FROM PaymentCharges pc
                INNER JOIN Payments p2 ON p2.Payment_ID = pc.Payment_ID
                WHERE pc.Charge_Type = 'M-PESA Fee' AND p2.Amount_Paid = p.Amount_Paid
                ORDER BY p2.Payment_Date DESC, pc.Charge_ID DESC
            ) fee
            WHERE {ChargeableWhere}
              AND (
                    (@WithdrawalId IS NOT NULL AND EXISTS (SELECT 1 FROM WithdrawalPayments wp
                                                           WHERE wp.Payment_ID = p.Payment_ID AND wp.Withdrawal_ID = @WithdrawalId))
                 OR (@WithdrawalId IS NULL AND NOT EXISTS (SELECT 1 FROM WithdrawalPayments wp WHERE wp.Payment_ID = p.Payment_ID))
              )
            ORDER BY p.Payment_Date, p.Payment_ID;";

        return await conn.QueryAsync<ChargeablePaymentRow>(sql, new { WithdrawalId = withdrawalId });
    }

    // Withdrawals that still have payments with no charge logged, newest
    // first, labelled with how many. keepWithdrawalId stays listed even at
    // zero, so the one just finished doesn't vanish from the dropdown.
    public async Task<IEnumerable<SimpleOption>> GetWithdrawalsForChargesAsync(string? keepWithdrawalId = null)
    {
        using var conn = _db.CreateConnection();

        var sql = $@"
            SELECT w.Withdrawal_ID AS Id,
                   w.Withdrawal_ID + ' - ' + FORMAT(w.Withdrawal_Date,'yyyy-MM-dd')
                   + ' - Sh.' + FORMAT(w.Amount,'N2')
                   + ' - ' + CAST(ISNULL(c.n, 0) AS VARCHAR(10)) + ' to charge' AS Label
            FROM BankWithdrawals w
            OUTER APPLY (
                SELECT COUNT(DISTINCT p.Payment_ID) AS n
                FROM WithdrawalPayments wp
                INNER JOIN Payments p ON p.Payment_ID = wp.Payment_ID
                WHERE wp.Withdrawal_ID = w.Withdrawal_ID AND {ChargeableWhere}
            ) c
            WHERE ISNULL(c.n, 0) > 0 OR w.Withdrawal_ID = @KeepWithdrawalId
            ORDER BY w.Withdrawal_Date DESC;";

        return await conn.QueryAsync<SimpleOption>(sql, new { KeepWithdrawalId = keepWithdrawalId });
    }

    // One charge per ticked payment, all in one transaction: if the
    // database refuses any of them (e.g. trg_PaymentCharges_
    // ValidateWithdrawal - the withdrawal didn't fund that payment), none
    // are saved.
    public async Task<IReadOnlyList<string>> CreateChargesAsync(string? withdrawalId, string chargeType, string? notes,
        IReadOnlyList<(string PaymentId, decimal Amount)> lines)
    {
        using var conn = (Microsoft.Data.SqlClient.SqlConnection)_db.CreateConnection();
        conn.Open();
        using var transaction = conn.BeginTransaction();

        const string sql = @"
            DECLARE @Inserted TABLE (Charge_ID NVARCHAR(40));
            INSERT INTO PaymentCharges (Payment_ID, Withdrawal_ID, Charge_Type, Charge_Amount, Notes)
            OUTPUT INSERTED.Charge_ID INTO @Inserted
            VALUES (@PaymentId, @WithdrawalId, @ChargeType, @Amount, @Notes);
            SELECT Charge_ID FROM @Inserted;";

        try
        {
            var ids = new List<string>();
            foreach (var line in lines)
            {
                ids.Add((await conn.ExecuteScalarAsync<string>(sql, new
                {
                    line.PaymentId,
                    WithdrawalId = withdrawalId,
                    ChargeType = chargeType,
                    line.Amount,
                    Notes = notes
                }, transaction))!);
            }
            transaction.Commit();
            return ids;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // ------------------------------------------------------------------
    // Account charges (bank-initiated, not tied to a payment/withdrawal)
    // ------------------------------------------------------------------

    public async Task<string> CreateAccountChargeAsync(AccountChargeInputModel input)
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            INSERT INTO AccountCharges (Charge_Date, Bank_Account, Charge_Type, Charge_Amount, Notes)
            OUTPUT INSERTED.Charge_ID
            VALUES (@Charge_Date, @Bank_Account, @Charge_Type, @Charge_Amount, @Notes);";

        return await conn.ExecuteScalarAsync<string>(sql, input);
    }

    public async Task<IEnumerable<AccountChargeRow>> GetAccountChargesAsync()
    {
        using var conn = _db.CreateConnection();

        const string sql = @"
            SELECT Charge_ID, Charge_Date, Bank_Account, Charge_Type, Charge_Amount, Notes
            FROM AccountCharges
            ORDER BY Charge_Date DESC, Charge_ID DESC;";

        return await conn.QueryAsync<AccountChargeRow>(sql);
    }

    // ------------------------------------------------------------------
    // Additional allocations on an existing payment
    // ------------------------------------------------------------------

    public async Task AddAllocationAsync(AddAllocationInputModel input)
    {
        using var conn = _db.CreateConnection();

        // trg_PaymentAllocations_RequireApproval and trg_PaymentStatusUpdate
        // both fire here exactly as they do for a brand-new payment - a
        // second voucher added to an existing payment goes through the
        // same approval-eligibility and over-allocation checks.
        const string sql = @"
            INSERT INTO PaymentAllocations (Payment_ID, Voucher_ID, Allocated_Amount)
            VALUES (@Payment_ID, @Voucher_ID, @Allocated_Amount);";

        await conn.ExecuteAsync(sql, input);
    }
}
