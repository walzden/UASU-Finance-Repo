-- No USE statement on purpose: run this with the target database chosen
-- explicitly (sqlcmd -d UASU_Finance_Test, or the SSMS database picker),
-- so it can't land on the live database by accident. Apply it to
-- UASU_Finance_Test first; run it on UASU_Finance_Web only once signed
-- off in dev, and take a backup before you do. Safe to re-run.
-- Requires SQL/039 and SQL/040 (OfficialReimbursementVouchers).

-- ====================================================================
-- Flag debts to officials that are reimbursements.
--
-- When an official pays for something on the union's behalf out of
-- their own pocket - meals for the election board, the Form Q fee,
-- paying someone to help with the RTU audit forms - it is recorded as a
-- debt to that official and later settled by a voucher linked to the
-- debt. The spending itself is real union spending on its proper budget
-- line (Meals, Audit, ...), so those vouchers stay exactly as they are.
-- But the official was only paid back, not paid, so the payment must
-- not count towards Official Totals.
--
-- Until now SQL/039 recognised such debts only by the words
-- "Contribution on behalf of UASU" in the description, which missed
-- reimbursements described any other way. This adds an explicit flag:
--
--   Debt_Register.Is_Reimbursement  BIT NOT NULL DEFAULT 0
--
-- and makes OfficialReimbursementVouchers include any voucher linked
-- (Debt_Link or VoucherDebts) to a flagged debt. The description rule
-- is kept too, so a debt typed with that wording is still caught before
-- the New Debt form gains a tick box for the flag.
--
-- Not moved to BUD-020/021 on purpose: those record an official lending
-- the union cash (income in, repayment out). These were payments made
-- for the union, whose cost belongs on the budget line it was for.
--
-- Backfill
--   - Every debt the SQL/039 description rule already catches.
--   - Reimbursements recorded before this flag existed, each matched on
--     ID, official AND description so a database where those IDs mean
--     something else is left alone:
--       DBT-002  OF-012  Form Q update fee on behalf of UASU      3,100
--       DBT-003  OF-012  Lunch and tea for Election Board ...     6,375
--       DBT-036  OF-012  RTU Audit                                7,000
--       DBT-037  OF-012  RTU Audit                                5,000
--
-- Only Official Totals change: the vouchers, payments, budget
-- performance, cash book and Monthly Certification do not.
-- ====================================================================

IF COL_LENGTH('Debt_Register', 'Is_Reimbursement') IS NULL
    ALTER TABLE Debt_Register ADD Is_Reimbursement BIT NOT NULL
        CONSTRAINT DF_Debt_Register_Is_Reimbursement DEFAULT 0;
GO

UPDATE Debt_Register SET Is_Reimbursement = 1
WHERE Is_Reimbursement = 0
  AND (   [Description] LIKE '%Contribution on behalf of UASU%'
       OR (Debt_ID = 'DBT-002' AND Official_link = 'OF-012' AND [Description] LIKE 'Form Q update fee%')
       OR (Debt_ID = 'DBT-003' AND Official_link = 'OF-012' AND [Description] LIKE 'Lunch and tea for Election Board%')
       OR (Debt_ID = 'DBT-036' AND Official_link = 'OF-012' AND [Description] = 'RTU Audit')
       OR (Debt_ID = 'DBT-037' AND Official_link = 'OF-012' AND [Description] = 'RTU Audit'));
PRINT CAST(@@ROWCOUNT AS VARCHAR(10)) + ' debt(s) flagged as reimbursements.';
GO

CREATE OR ALTER VIEW OfficialReimbursementVouchers AS
-- Advances from officials and their repayment (SQL/039).
SELECT v.Voucher_ID
FROM Vouchers v
WHERE v.Budget_Link IN ('BUD-020', 'BUD-021')
   -- Debts that only pay an official back: flagged (this script), or
   -- described as a contribution on behalf of UASU (SQL/039).
   OR EXISTS (SELECT 1 FROM Debt_Register d
              WHERE (d.Is_Reimbursement = 1
                     OR d.[Description] LIKE '%Contribution on behalf of UASU%')
                AND (d.Debt_ID = v.Debt_Link
                     OR EXISTS (SELECT 1 FROM VoucherDebts vd
                                WHERE vd.Voucher_ID = v.Voucher_ID AND vd.Debt_ID = d.Debt_ID)))
   -- Cash float retirement vouchers (SQL/040).
   OR EXISTS (SELECT 1 FROM CashFloatReceipts cr
              WHERE cr.Voucher_ID = v.Voucher_ID);
GO
