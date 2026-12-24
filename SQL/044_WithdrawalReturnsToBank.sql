-- ====================================================================
-- 044: Unused withdrawn cash deposited back into the bank
-- ====================================================================
-- A withdrawal of 10,000 of which only 8,000 was paid out leaves 2,000
-- of cash that is often deposited straight back into the account. That
-- deposit is a contra entry (Cash -> Bank), not income and not an
-- expense. Until now there was nowhere to record it, so the 2,000 sat on
-- the withdrawal as "Remaining" for ever, book cash was 2,000 too high
-- and book bank 2,000 too low against the statement.
--
-- What this adds
--   1. BankWithdrawalReturns: one row per deposit of unused cash, tied to
--      the withdrawal the cash came from (RTB-0001, RTB-0002, ...).
--   2. BankReconciliation: a new TotalReturned column, and
--      UnallocatedBalance now also nets off what was returned:
--          Withdrawal = Allocated + Charges + Returned + Unallocated
--      Every page that reads UnallocatedBalance (Withdrawals "Remaining",
--      the free balance offered for payments and cash floats, Monthly
--      Certification's variance hints, Form R serials) follows
--      automatically.
--   3. trg_BankWithdrawalReturns_Validate:
--      - a return can't be dated before its withdrawal or in the future;
--      - a return can't be added, changed or removed in a month that has
--        already been certified (balances are cumulative, so it would
--        change certified figures);
--      - a return can't be more than the withdrawal still has free:
--        not paid out, not charged, not already returned, and not out
--        with a cash float custodian (fn_CashFloatPosition). Cash that is
--        out in a float must first be recorded as a float return.
--
-- The app (CertificationService.GetBookBalancesAsync and both cash books)
-- adds the matching Cash -/Bank + movement on Return_Date.
--
-- Run the whole script in one go. Take a backup first.
-- ====================================================================

-- --------------------------------------------------------------------
-- STEP 1: The table
-- --------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.sequences WHERE name = 'BankWithdrawalReturnSeq')
    CREATE SEQUENCE BankWithdrawalReturnSeq AS INT START WITH 1 INCREMENT BY 1;
GO

IF OBJECT_ID('BankWithdrawalReturns', 'U') IS NULL
BEGIN
    CREATE TABLE BankWithdrawalReturns (
        Return_ID NVARCHAR(20) NOT NULL
            CONSTRAINT DF_BankWithdrawalReturns_ID
                DEFAULT ('RTB-' + RIGHT('0000' + CONVERT(VARCHAR(10), NEXT VALUE FOR BankWithdrawalReturnSeq), 4))
            CONSTRAINT PK_BankWithdrawalReturns PRIMARY KEY,
        Withdrawal_ID NVARCHAR(20) NOT NULL
            CONSTRAINT FK_BankWithdrawalReturns_Withdrawal REFERENCES BankWithdrawals (Withdrawal_ID),
        Return_Date DATE NOT NULL,
        Amount DECIMAL(18,2) NOT NULL
            CONSTRAINT CK_BankWithdrawalReturns_Amount CHECK (Amount > 0),
        Reference_No NVARCHAR(50) NULL,     -- deposit slip / bank reference
        Notes NVARCHAR(255) NULL,
        Recorded_By NVARCHAR(20) NOT NULL
            CONSTRAINT FK_BankWithdrawalReturns_RecordedBy REFERENCES Ref_Officials (OfficialID),
        Recorded_Date DATETIME NOT NULL
            CONSTRAINT DF_BankWithdrawalReturns_RecordedDate DEFAULT (GETDATE())
    );

    CREATE INDEX IX_BankWithdrawalReturns_Withdrawal ON BankWithdrawalReturns (Withdrawal_ID);
END
GO

-- --------------------------------------------------------------------
-- STEP 2: BankReconciliation nets off returns
-- --------------------------------------------------------------------
--BankReconciliation view
--
-- FIX: a single Payment can be funded by MORE THAN ONE Withdrawal
-- (WithdrawalPayments is many-to-many). PaymentCharges can now record,
-- per charge, WHICH withdrawal actually incurred it (Withdrawal_ID),
-- since different withdrawals funding the same payment can each carry
-- their own separate fee. Two kinds of charge exist:
--   - Attributed charges  : Withdrawal_ID IS NOT NULL on the charge row
--                           -> report against that exact withdrawal
--   - Unattributed charges: Withdrawal_ID IS NULL on the charge row
--                           -> apportion pro-rata across the withdrawals
--                              that funded that payment (best-effort,
--                              used only when the source withdrawal
--                              genuinely isn't known)
-- Every CTE below aggregates by (Withdrawal_ID[, Payment_ID]) BEFORE the
-- final join, so nothing fans out or gets double-counted.
--
-- SQL/044: unused cash deposited back into the bank
-- (BankWithdrawalReturns) is netted off UnallocatedBalance too.
CREATE OR ALTER VIEW BankReconciliation AS
WITH WithdrawalAllocations AS (
    -- Total allocated to payments per withdrawal
    SELECT
        Withdrawal_ID,
        SUM(Allocated_Amount) AS TotalAllocated
    FROM WithdrawalPayments
    GROUP BY Withdrawal_ID
),
PaymentTotals AS (
    -- Total amount a payment received across ALL withdrawals that funded it
    -- (only needed to apportion unattributed charges)
    SELECT
        Payment_ID,
        SUM(Allocated_Amount) AS Payment_Total_From_Withdrawals
    FROM WithdrawalPayments
    GROUP BY Payment_ID
),
AttributedCharges AS (
    -- Charges recorded against a specific withdrawal: reported as-is,
    -- no math, no duplication risk
    SELECT
        Withdrawal_ID,
        SUM(Charge_Amount) AS Charge_Amount
    FROM PaymentCharges
    WHERE Withdrawal_ID IS NOT NULL
    GROUP BY Withdrawal_ID
),
UnattributedChargeTotals AS (
    -- Charges NOT tied to a specific withdrawal, aggregated once per payment
    SELECT
        Payment_ID,
        SUM(Charge_Amount) AS Total_Charge_Amount
    FROM PaymentCharges
    WHERE Withdrawal_ID IS NULL
    GROUP BY Payment_ID
),
ApportionedCharges AS (
    -- Best-effort pro-rata split of unattributed charges across the
    -- withdrawals that funded that payment
    SELECT
        wp.Withdrawal_ID,
        uct.Total_Charge_Amount * wp.Allocated_Amount
            / NULLIF(pt.Payment_Total_From_Withdrawals, 0) AS Charge_Amount
    FROM WithdrawalPayments wp
    INNER JOIN PaymentTotals pt ON pt.Payment_ID = wp.Payment_ID
    INNER JOIN UnattributedChargeTotals uct ON uct.Payment_ID = wp.Payment_ID
),
WithdrawalCharges AS (
    -- Combine attributed + apportioned charges, then collapse to one
    -- total per withdrawal
    SELECT Withdrawal_ID, SUM(Charge_Amount) AS TotalCharges
    FROM (
        SELECT Withdrawal_ID, Charge_Amount FROM AttributedCharges
        UNION ALL
        SELECT Withdrawal_ID, Charge_Amount FROM ApportionedCharges
    ) c
    GROUP BY Withdrawal_ID
),
WithdrawalReturns AS (
    -- Unused cash deposited back into the bank (SQL/044)
    SELECT Withdrawal_ID, SUM(Amount) AS TotalReturned
    FROM BankWithdrawalReturns
    GROUP BY Withdrawal_ID
)
SELECT
    w.Withdrawal_ID,
    w.Withdrawal_Date,
    w.Amount AS WithdrawalAmount,

    -- Total allocated to payments via this withdrawal
    ISNULL(wa.TotalAllocated,0) AS TotalAllocated,

    -- Net amount applied to vouchers (allocations minus this withdrawal's
    -- own charges)
    ISNULL(wa.TotalAllocated,0) - ISNULL(wc.TotalCharges,0) AS NetVoucherAmount,

    -- Transaction costs (bank/M-PESA fees) belonging to this withdrawal
    ISNULL(wc.TotalCharges,0) AS TotalCharges,

    -- Check balance: Withdrawal = Allocated + Charges + Returned
    w.Amount - ISNULL(wa.TotalAllocated,0) - ISNULL(wc.TotalCharges,0)
             - ISNULL(wr.TotalReturned,0) AS UnallocatedBalance,

    -- Unused cash deposited back into the bank (SQL/044)
    ISNULL(wr.TotalReturned,0) AS TotalReturned
FROM BankWithdrawals w
LEFT JOIN WithdrawalAllocations wa ON wa.Withdrawal_ID = w.Withdrawal_ID
LEFT JOIN WithdrawalCharges wc ON wc.Withdrawal_ID = w.Withdrawal_ID
LEFT JOIN WithdrawalReturns wr ON wr.Withdrawal_ID = w.Withdrawal_ID;
GO

-- --------------------------------------------------------------------
-- STEP 3: Validation
-- --------------------------------------------------------------------
CREATE OR ALTER TRIGGER trg_BankWithdrawalReturns_Validate
ON BankWithdrawalReturns
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Latest certified month: nothing on or before its last day may change.
    DECLARE @LockedTo DATE = (
        SELECT TOP 1 EOMONTH(DATEFROMPARTS(Period_Year, Period_Month, 1))
        FROM MonthlyCertifications
        ORDER BY Period_Year DESC, Period_Month DESC);

    IF @LockedTo IS NOT NULL AND EXISTS (
        SELECT 1 FROM inserted WHERE Return_Date <= @LockedTo
        UNION ALL
        SELECT 1 FROM deleted WHERE Return_Date <= @LockedTo
    )
    BEGIN
        RAISERROR('That month has already been certified, so a deposit dated in it can''t be added, changed or removed - it would change certified figures. Date it after the last certified month and explain it in that month''s certification notes.',16,1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    IF EXISTS (SELECT 1 FROM inserted WHERE Return_Date > CAST(GETDATE() AS DATE))
    BEGIN
        RAISERROR('A deposit can''t be dated in the future.',16,1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    IF EXISTS (
        SELECT 1 FROM inserted i
        INNER JOIN BankWithdrawals w ON w.Withdrawal_ID = i.Withdrawal_ID
        WHERE i.Return_Date < w.Withdrawal_Date
    )
    BEGIN
        RAISERROR('A deposit can''t be dated before the withdrawal its cash came from.',16,1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    -- Free = not paid out, not charged, not already returned, not in a float.
    IF EXISTS (
        SELECT 1
        FROM BankReconciliation br
        LEFT JOIN (
            SELECT Withdrawal_ID, SUM(BookOutstanding) AS InFloats
            FROM dbo.fn_CashFloatPosition('9999-12-31')
            WHERE Withdrawal_ID IS NOT NULL
            GROUP BY Withdrawal_ID
        ) fl ON fl.Withdrawal_ID = br.Withdrawal_ID
        WHERE br.Withdrawal_ID IN (SELECT Withdrawal_ID FROM inserted)
          AND br.UnallocatedBalance - ISNULL(fl.InFloats, 0) < 0
    )
    BEGIN
        RAISERROR('That is more than the withdrawal has left. Only cash not yet paid out, charged, already deposited or out in a cash float can be deposited back. Record any float cash as a float return first.',16,1);
        ROLLBACK TRANSACTION;
        RETURN;
    END
END;
GO
