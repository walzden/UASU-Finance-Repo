-- No USE statement on purpose: run this with the target database chosen
-- explicitly (sqlcmd -d UASU_Finance_Test, or the SSMS database picker),
-- so it can't land on the live database by accident. Apply it to
-- UASU_Finance_Test first; run it on UASU_Finance_Web only once signed
-- off in dev, and take a backup before you do. Safe to re-run.

-- ====================================================================
-- Official totals leave out reimbursements.
--
-- Some payments to an official only give back money the official put
-- up for the union. They are not allowances or honoraria, so they must
-- not count towards what the official was paid:
--
--   1. Advances from officials: the money put up is BUD-020 (Income)
--      and paying it back is BUD-021 (Expense).
--   2. Contributions an official paid on the union's behalf (a standard
--      KSh. 10,000 bereavement contribution), recorded as a debt to the
--      official whose description says "Contribution on behalf of UASU",
--      and later settled by a voucher linked to that debt.
--
-- OfficialReimbursementVouchers is the one definition of these. The
-- OfficialTotalsBy* views (SQL/019) are re-created unchanged apart from
-- leaving them out, and ReportService's detail and budget-line queries
-- use the same view, so every figure on Reports/OfficialTotals still
-- adds up. Other debts to officials, such as representation allowances
-- owed for attending a burial, are real payments and are still counted.
-- ====================================================================

CREATE OR ALTER VIEW OfficialReimbursementVouchers AS
SELECT v.Voucher_ID
FROM Vouchers v
WHERE v.Budget_Link IN ('BUD-020', 'BUD-021')
   OR EXISTS (SELECT 1 FROM Debt_Register d
              WHERE d.[Description] LIKE '%Contribution on behalf of UASU%'
                AND (d.Debt_ID = v.Debt_Link
                     OR EXISTS (SELECT 1 FROM VoucherDebts vd
                                WHERE vd.Voucher_ID = v.Voucher_ID AND vd.Debt_ID = d.Debt_ID)));
GO

CREATE OR ALTER VIEW OfficialTotalsByMonth AS
SELECT
    YEAR(v.VoucherDate) AS Year,
    MONTH(v.VoucherDate) AS SortKey,
    DATENAME(MONTH, v.VoucherDate) + ' ' + CAST(YEAR(v.VoucherDate) AS VARCHAR(4)) AS PeriodLabel,
    o.OfficialID, o.FullName, o.Role,
    SUM(pa.Allocated_Amount) AS TotalPaid
FROM Vouchers v
INNER JOIN PaymentAllocations pa ON v.Voucher_ID = pa.Voucher_ID
INNER JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
WHERE v.Transaction_Type = 'Expense'
  AND NOT EXISTS (SELECT 1 FROM OfficialReimbursementVouchers r WHERE r.Voucher_ID = v.Voucher_ID)
GROUP BY YEAR(v.VoucherDate), MONTH(v.VoucherDate), DATENAME(MONTH, v.VoucherDate),
         o.OfficialID, o.FullName, o.Role;
GO

CREATE OR ALTER VIEW OfficialTotalsByQuarter AS
SELECT
    YEAR(v.VoucherDate) AS Year,
    DATEPART(QUARTER, v.VoucherDate) AS SortKey,
    'Q' + CAST(DATEPART(QUARTER, v.VoucherDate) AS VARCHAR(1)) + ' ' + CAST(YEAR(v.VoucherDate) AS VARCHAR(4)) AS PeriodLabel,
    o.OfficialID, o.FullName, o.Role,
    SUM(pa.Allocated_Amount) AS TotalPaid
FROM Vouchers v
INNER JOIN PaymentAllocations pa ON v.Voucher_ID = pa.Voucher_ID
INNER JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
WHERE v.Transaction_Type = 'Expense'
  AND NOT EXISTS (SELECT 1 FROM OfficialReimbursementVouchers r WHERE r.Voucher_ID = v.Voucher_ID)
GROUP BY YEAR(v.VoucherDate), DATEPART(QUARTER, v.VoucherDate),
         o.OfficialID, o.FullName, o.Role;
GO

CREATE OR ALTER VIEW OfficialTotalsByHalfYear AS
SELECT
    YEAR(v.VoucherDate) AS Year,
    CASE WHEN MONTH(v.VoucherDate) <= 6 THEN 1 ELSE 2 END AS SortKey,
    'H' + CAST(CASE WHEN MONTH(v.VoucherDate) <= 6 THEN 1 ELSE 2 END AS VARCHAR(1))
        + ' ' + CAST(YEAR(v.VoucherDate) AS VARCHAR(4)) AS PeriodLabel,
    o.OfficialID, o.FullName, o.Role,
    SUM(pa.Allocated_Amount) AS TotalPaid
FROM Vouchers v
INNER JOIN PaymentAllocations pa ON v.Voucher_ID = pa.Voucher_ID
INNER JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
WHERE v.Transaction_Type = 'Expense'
  AND NOT EXISTS (SELECT 1 FROM OfficialReimbursementVouchers r WHERE r.Voucher_ID = v.Voucher_ID)
GROUP BY YEAR(v.VoucherDate), CASE WHEN MONTH(v.VoucherDate) <= 6 THEN 1 ELSE 2 END,
         o.OfficialID, o.FullName, o.Role;
GO

CREATE OR ALTER VIEW OfficialTotalsByYear AS
SELECT
    YEAR(v.VoucherDate) AS Year,
    1 AS SortKey,
    CAST(YEAR(v.VoucherDate) AS VARCHAR(4)) AS PeriodLabel,
    o.OfficialID, o.FullName, o.Role,
    SUM(pa.Allocated_Amount) AS TotalPaid
FROM Vouchers v
INNER JOIN PaymentAllocations pa ON v.Voucher_ID = pa.Voucher_ID
INNER JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
WHERE v.Transaction_Type = 'Expense'
  AND NOT EXISTS (SELECT 1 FROM OfficialReimbursementVouchers r WHERE r.Voucher_ID = v.Voucher_ID)
GROUP BY YEAR(v.VoucherDate), o.OfficialID, o.FullName, o.Role;
GO

CREATE OR ALTER VIEW OfficialTotalsAllTime AS
SELECT
    o.OfficialID, o.FullName, o.Role,
    SUM(pa.Allocated_Amount) AS TotalPaid
FROM Vouchers v
INNER JOIN PaymentAllocations pa ON v.Voucher_ID = pa.Voucher_ID
INNER JOIN Ref_Officials o ON o.OfficialID = v.Official_Link
WHERE v.Transaction_Type = 'Expense'
  AND NOT EXISTS (SELECT 1 FROM OfficialReimbursementVouchers r WHERE r.Voucher_ID = v.Voucher_ID)
GROUP BY o.OfficialID, o.FullName, o.Role;
GO
