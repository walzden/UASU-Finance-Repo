-- No USE statement on purpose: run this with the target database chosen
-- explicitly (sqlcmd -d UASU_Finance_Test, or the SSMS database picker),
-- so it can't land on the live database by accident. Apply it to
-- UASU_Finance_Test first; run it on UASU_Finance_Web only once signed
-- off in dev, and take a backup before you do. Safe to re-run.
-- Requires SQL/032 (cash floats) and SQL/039 (OfficialReimbursementVouchers).

-- ====================================================================
-- Official totals leave out cash float retirements.
--
-- When a float is retired (SQL/032, CashFloatService.RetireAsync), the
-- app raises one Expense voucher per budget line with the float's
-- custodian as payee (Payee_Category = 'Official', Official_Link =
-- Custodian_ID). That is only how the float's spending reaches the
-- books: the custodian did not receive that money, they paid it out on
-- the union's behalf - to suppliers, or as transport tokens to many
-- members at an AGM. Who was actually paid is on each receipt
-- (CashFloatReceipts.Vendor). Counting those vouchers as paid to the
-- custodian made a float holder look as if they had been paid the
-- whole float.
--
-- A retirement voucher is any voucher a float receipt points at
-- (CashFloatReceipts.Voucher_ID). This adds them to
-- OfficialReimbursementVouchers, the one list of vouchers that are not
-- payments to the official named on them. The OfficialTotalsBy* views
-- (SQL/039) and ReportService's detail and budget-line queries already
-- exclude that list, so every Official Totals figure follows without
-- any other change, and the Detail sheet still sums to the totals.
--
-- What does NOT change: retirement, approval, settlement, the cash
-- book, budget performance and Monthly Certification. Only the Official
-- Totals report is affected.
--
-- Worth knowing
--   - It is retrospective: floats already retired drop out of their
--     custodian's totals in past periods too, so an Official Totals
--     report printed before this will not match one printed after.
--   - An allowance paid to an official FROM a float no longer counts
--     towards that official (a receipt's payee is free text, not linked
--     to Ref_Officials). Pay officials' allowances by an ordinary voucher
--     to the official, not through a float.
--   - A rejected retirement voucher whose receipts were retired again
--     onto a new voucher drops out of this list, which is harmless: a
--     rejected voucher has no payment, so it was never in the totals.
-- ====================================================================

-- Optional, before running: what each custodian's all-time total will
-- drop by.
--
-- SELECT o.OfficialID, o.FullName, SUM(pa.Allocated_Amount) AS DropsBy
-- FROM Vouchers v
-- INNER JOIN PaymentAllocations pa ON pa.Voucher_ID = v.Voucher_ID
-- INNER JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
-- WHERE v.Transaction_Type = 'Expense'
--   AND EXISTS (SELECT 1 FROM CashFloatReceipts cr WHERE cr.Voucher_ID = v.Voucher_ID)
--   AND NOT EXISTS (SELECT 1 FROM OfficialReimbursementVouchers r WHERE r.Voucher_ID = v.Voucher_ID)
-- GROUP BY o.OfficialID, o.FullName
-- ORDER BY DropsBy DESC;

CREATE OR ALTER VIEW OfficialReimbursementVouchers AS
-- Reimbursements (SQL/039), unchanged.
SELECT v.Voucher_ID
FROM Vouchers v
WHERE v.Budget_Link IN ('BUD-020', 'BUD-021')
   OR EXISTS (SELECT 1 FROM Debt_Register d
              WHERE d.[Description] LIKE '%Contribution on behalf of UASU%'
                AND (d.Debt_ID = v.Debt_Link
                     OR EXISTS (SELECT 1 FROM VoucherDebts vd
                                WHERE vd.Voucher_ID = v.Voucher_ID AND vd.Debt_ID = d.Debt_ID)))
   -- Cash float retirement vouchers (this script).
   OR EXISTS (SELECT 1 FROM CashFloatReceipts cr
              WHERE cr.Voucher_ID = v.Voucher_ID);
GO
