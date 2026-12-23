-- ====================================================================
-- 043: One approver per voucher, with a treasury countersign when the
--      payee is the Chairman or the Chapter Secretary
-- ====================================================================
-- Labour Relations (Accounts) Regulations 2014, reg. 6(1)(a), asks for the
-- signature of "the person empowered to authorize" the payment - one
-- person - and the UASU constitution names both the Chairperson and the
-- Chapter Secretary as responsible financial officers. So:
--
--   * An ordinary voucher is fully approved by ONE sign-off from either
--     the Chairman or the Chapter Secretary (it used to need both).
--   * A voucher paying the Chairman or the Chapter Secretary still needs
--     one Chairman/Chapter Secretary sign-off (the payee may give it
--     themselves), AND a countersign from the treasury officer who did
--     NOT prepare it: the Deputy Treasurer if the Treasurer created it,
--     the Treasurer if the Deputy Treasurer did. Vouchers created before
--     this script have no recorded creator, so either treasury officer
--     may countersign those.
--   * Treasury officers sign off nothing else, and never a voucher they
--     prepared.
--   * A voucher fully approved under the old two-signature rule stays
--     fully approved (nothing already approved or paid changes status).
--   * Once a voucher is fully approved no further decision (approve or
--     reject) can be recorded on it; a rejection is still final.
--
-- Steps:
--   1. Vouchers.Created_By (who prepared it), set by the app from now on.
--   2. VoucherApprovalStatus: new rule for FullyApproved, plus
--      NeedsTreasury / TreasuryApproved / TreasuryRejected / Created_By.
--      VoucherPaymentEligible and trg_PaymentAllocations_RequireApproval
--      read only FullyApproved, so payment eligibility follows
--      automatically.
--   3. trg_Voucher_Approvals_Validate rewritten for the new rule.
--
-- Run the whole script in one go. Take a backup first.
-- ====================================================================

-- --------------------------------------------------------------------
-- STEP 1: Who prepared the voucher
-- --------------------------------------------------------------------
IF COL_LENGTH('Vouchers', 'Created_By') IS NULL
BEGIN
    ALTER TABLE Vouchers ADD Created_By NVARCHAR(20) NULL
        CONSTRAINT FK_Vouchers_CreatedBy REFERENCES Ref_Officials (OfficialID);
END
GO

-- --------------------------------------------------------------------
-- STEP 2: Approval status under the new rule
-- --------------------------------------------------------------------
-- NeedsTreasury goes by the payee's role, not whether they are still in
-- office, so a voucher's requirement doesn't change if the Chairman or
-- Chapter Secretary hands over while it is waiting.
CREATE OR ALTER VIEW VoucherApprovalStatus AS
WITH s AS (
    SELECT
        v.Voucher_ID,
        v.Created_By,
        CASE WHEN p.Role IN ('Chairman', 'Chapter Secretary') THEN 1 ELSE 0 END AS NeedsTreasury,
        MAX(CASE WHEN o.Role = 'Chairman' AND va.Approval_Status = 'Approved'
                 THEN 1 ELSE 0 END) AS ChairmanApproved,
        MAX(CASE WHEN o.Role = 'Chapter Secretary' AND va.Approval_Status = 'Approved'
                 THEN 1 ELSE 0 END) AS ChapterSecretaryApproved,
        MAX(CASE WHEN o.Role = 'Chairman' AND va.Approval_Status = 'Rejected'
                 THEN 1 ELSE 0 END) AS ChairmanRejected,
        MAX(CASE WHEN o.Role = 'Chapter Secretary' AND va.Approval_Status = 'Rejected'
                 THEN 1 ELSE 0 END) AS ChapterSecretaryRejected,
        MAX(CASE WHEN o.Role IN ('Treasurer', 'Deputy Treasurer') AND va.Approval_Status = 'Approved'
                 THEN 1 ELSE 0 END) AS TreasuryApproved,
        MAX(CASE WHEN o.Role IN ('Treasurer', 'Deputy Treasurer') AND va.Approval_Status = 'Rejected'
                 THEN 1 ELSE 0 END) AS TreasuryRejected
    FROM Vouchers v
    LEFT JOIN Ref_Officials p ON p.OfficialID = v.Official_Link
    LEFT JOIN Voucher_Approvals va ON va.Voucher_ID = v.Voucher_ID
    LEFT JOIN Ref_Officials o ON o.OfficialID = va.Approver_ID
    GROUP BY v.Voucher_ID, v.Created_By, p.Role
)
SELECT
    Voucher_ID,
    ChairmanApproved,
    ChapterSecretaryApproved,
    ChairmanRejected,
    ChapterSecretaryRejected,
    NeedsTreasury,
    TreasuryApproved,
    TreasuryRejected,
    Created_By,
    CASE
        -- Old rule (both signed): kept so nothing already approved changes.
        WHEN ChairmanApproved = 1 AND ChapterSecretaryApproved = 1 THEN 1
        -- New rule: one of the two, plus treasury when the payee is one of them.
        WHEN (ChairmanApproved = 1 OR ChapterSecretaryApproved = 1)
         AND (NeedsTreasury = 0 OR TreasuryApproved = 1) THEN 1
        ELSE 0
    END AS FullyApproved
FROM s;
GO

-- --------------------------------------------------------------------
-- STEP 3: Who may record a decision
-- --------------------------------------------------------------------
CREATE OR ALTER TRIGGER trg_Voucher_Approvals_Validate
ON Voucher_Approvals
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;

    -- Only the four current officers who take part in approval.
    IF EXISTS (
        SELECT 1
        FROM inserted i
        LEFT JOIN Ref_Officials o ON o.OfficialID = i.Approver_ID
        WHERE o.OfficialID IS NULL
           OR o.Role NOT IN ('Chairman', 'Chapter Secretary', 'Treasurer', 'Deputy Treasurer')
           OR o.IsCurrent = 0
    )
    BEGIN
        RAISERROR('Only the current Chairman, Chapter Secretary, Treasurer or Deputy Treasurer may approve or reject a voucher.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    -- Treasury officers decide only vouchers that pay the Chairman or
    -- the Chapter Secretary.
    IF EXISTS (
        SELECT 1
        FROM inserted i
        INNER JOIN Ref_Officials o ON o.OfficialID = i.Approver_ID
        INNER JOIN Vouchers v ON v.Voucher_ID = i.Voucher_ID
        LEFT JOIN Ref_Officials p ON p.OfficialID = v.Official_Link
        WHERE o.Role IN ('Treasurer', 'Deputy Treasurer')
          AND ISNULL(p.Role, '') NOT IN ('Chairman', 'Chapter Secretary')
    )
    BEGIN
        RAISERROR('The Treasurer and Deputy Treasurer only countersign vouchers that pay the Chairman or the Chapter Secretary.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    -- ...and never one they prepared, or one paying themselves.
    IF EXISTS (
        SELECT 1
        FROM inserted i
        INNER JOIN Ref_Officials o ON o.OfficialID = i.Approver_ID
        INNER JOIN Vouchers v ON v.Voucher_ID = i.Voucher_ID
        WHERE o.Role IN ('Treasurer', 'Deputy Treasurer')
          AND (v.Created_By = i.Approver_ID OR v.Official_Link = i.Approver_ID)
    )
    BEGIN
        RAISERROR('You prepared this voucher, so the other treasury officer must countersign it.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    -- One approval per side: one from the Chairman/Chapter Secretary,
    -- and (where needed) one from treasury. This also covers the old
    -- same-role duplicate check.
    IF EXISTS (
        SELECT 1
        FROM inserted i
        INNER JOIN Ref_Officials o ON o.OfficialID = i.Approver_ID
        WHERE i.Approval_Status = 'Approved'
          AND EXISTS (
              SELECT 1
              FROM Voucher_Approvals va
              INNER JOIN Ref_Officials o2 ON o2.OfficialID = va.Approver_ID
              WHERE va.Voucher_ID = i.Voucher_ID
                AND va.Approval_Status = 'Approved'
                AND va.Approval_ID <> i.Approval_ID
                AND CASE WHEN o2.Role IN ('Treasurer', 'Deputy Treasurer') THEN 'T' ELSE 'C' END
                  = CASE WHEN o.Role  IN ('Treasurer', 'Deputy Treasurer') THEN 'T' ELSE 'C' END
          )
    )
    BEGIN
        RAISERROR('This voucher already has that sign-off.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    -- A rejection is final, regardless of who votes next.
    IF EXISTS (
        SELECT 1
        FROM inserted i
        WHERE i.Approval_Status = 'Approved'
          AND EXISTS (
              SELECT 1 FROM Voucher_Approvals va
              WHERE va.Voucher_ID = i.Voucher_ID
                AND va.Approval_Status = 'Rejected'
                AND va.Approval_ID <> i.Approval_ID
          )
    )
    BEGIN
        RAISERROR('This voucher was already rejected and can no longer be approved.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END

    -- Once fully approved (counting only the decisions already there),
    -- the voucher can't be rejected either.
    IF EXISTS (
        SELECT 1
        FROM inserted i
        INNER JOIN Vouchers v ON v.Voucher_ID = i.Voucher_ID
        LEFT JOIN Ref_Officials p ON p.OfficialID = v.Official_Link
        CROSS APPLY (
            SELECT
                MAX(CASE WHEN o.Role = 'Chairman' THEN 1 ELSE 0 END) AS Chair,
                MAX(CASE WHEN o.Role = 'Chapter Secretary' THEN 1 ELSE 0 END) AS Sec,
                MAX(CASE WHEN o.Role IN ('Treasurer', 'Deputy Treasurer') THEN 1 ELSE 0 END) AS Treasury
            FROM Voucher_Approvals va
            INNER JOIN Ref_Officials o ON o.OfficialID = va.Approver_ID
            WHERE va.Voucher_ID = i.Voucher_ID
              AND va.Approval_Status = 'Approved'
              AND va.Approval_ID NOT IN (SELECT Approval_ID FROM inserted)
        ) a
        WHERE i.Approval_Status = 'Rejected'
          AND (   (a.Chair = 1 AND a.Sec = 1)
               OR ((a.Chair = 1 OR a.Sec = 1)
                   AND (ISNULL(p.Role, '') NOT IN ('Chairman', 'Chapter Secretary') OR a.Treasury = 1)))
    )
    BEGIN
        RAISERROR('This voucher is already fully approved and can no longer be rejected.', 16, 1);
        ROLLBACK TRANSACTION;
        RETURN;
    END
END;
GO
