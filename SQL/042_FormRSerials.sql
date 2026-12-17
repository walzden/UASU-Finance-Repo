-- No USE statement on purpose: run this with the target database chosen
-- explicitly (sqlcmd -d UASU_Finance_Preview, or the SSMS database
-- picker), so it can't land on the live database by accident.
--
-- PROOF OF CONCEPT: apply to UASU_Finance_Preview only. Do not run it on
-- UASU_Finance_Web until the Form R serial / Form V (Aggregated) design
-- has been signed off, and take a backup before you do.

-- ====================================================================
-- Stored Form R serial numbers.
--
-- Until now a Form R had no number of its own: the red "No." printed on
-- it was simply the bank withdrawal's ID, and it was rebuilt from the
-- data every time it was opened. This gives each Form R a permanent
-- serial (R-0042/26: the 42nd Form R dated in 2026), issued once by the
-- Treasurer or Deputy Treasurer, that is printed on the Form R as a red
-- stamp and used as the voucher number of its one line in the
-- Form V (Aggregated) cash book.
--
-- A Form R covers either
--   - one bank withdrawal (Withdrawal_ID set): every payment the
--     withdrawal funded, exactly as the Form R page already attributes
--     them; or
--   - a set of expense payments made with no withdrawal behind them
--     (Withdrawal_ID NULL, payments listed in FormR_Payments).
--
-- Rules (enforced here, not just in the app)
--   - Serials run without gaps within a year. They are never deleted or
--     reused; a mistaken Form R is voided (with who, when and why) and
--     its withdrawal/payments can then go on a new Form R.
--   - Only a Treasurer or Deputy Treasurer can issue or void a Form R.
--   - A withdrawal or payment can be on at most one live Form R.
--   - Once issued, a Form R's number, date, withdrawal and total cannot
--     be changed; voiding is final.
--   - Total_At_Issue is a snapshot: the pages warn if the live figures
--     behind a Form R no longer match what was issued.
--
-- What this changes: two new tables and two triggers. Nothing existing
-- is altered. Each step is its own batch (GO); if a step errors, stop.
-- ====================================================================

-- The filtered index below needs QUOTED_IDENTIFIER ON, which sqlcmd
-- leaves off unless run with -I (SSMS has it on already).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- --------------------------------------------------------------------
-- STEP 1: Tables
-- --------------------------------------------------------------------
CREATE TABLE FormR_Serials (
    FormR_No NVARCHAR(20) NOT NULL
        CONSTRAINT PK_FormR_Serials PRIMARY KEY,
    Serial_Year INT NOT NULL,
    Serial_Seq INT NOT NULL,
    Form_Date DATE NOT NULL,
    Withdrawal_ID NVARCHAR(20) NULL
        CONSTRAINT FK_FormR_Serials_Withdrawal FOREIGN KEY REFERENCES BankWithdrawals(Withdrawal_ID),
    Total_At_Issue DECIMAL(18,2) NOT NULL,
    Issued_By NVARCHAR(20) NOT NULL
        CONSTRAINT FK_FormR_Serials_IssuedBy FOREIGN KEY REFERENCES Ref_Officials(OfficialID),
    Issued_Date DATETIME NOT NULL
        CONSTRAINT DF_FormR_Serials_IssuedDate DEFAULT (GETDATE()),
    Voided_Date DATETIME NULL,
    Voided_By NVARCHAR(20) NULL
        CONSTRAINT FK_FormR_Serials_VoidedBy FOREIGN KEY REFERENCES Ref_Officials(OfficialID),
    Void_Reason NVARCHAR(300) NULL,

    CONSTRAINT UQ_FormR_Serials_YearSeq UNIQUE (Serial_Year, Serial_Seq),
    CONSTRAINT CK_FormR_Serials_No CHECK (
        FormR_No = 'R-' + RIGHT('0000' + CONVERT(VARCHAR(10), Serial_Seq), 4)
                 + '/' + RIGHT(CONVERT(VARCHAR(4), Serial_Year), 2)),
    CONSTRAINT CK_FormR_Serials_Year CHECK (Serial_Year = YEAR(Form_Date)),
    CONSTRAINT CK_FormR_Serials_Seq CHECK (Serial_Seq > 0),
    CONSTRAINT CK_FormR_Serials_Voided CHECK (
        (Voided_Date IS NULL AND Voided_By IS NULL AND Void_Reason IS NULL)
     OR (Voided_Date IS NOT NULL AND Voided_By IS NOT NULL
         AND Void_Reason IS NOT NULL AND LEN(LTRIM(RTRIM(Void_Reason))) > 0))
);
GO

-- At most one live Form R per withdrawal.
CREATE UNIQUE INDEX UX_FormR_Serials_LiveWithdrawal
    ON FormR_Serials (Withdrawal_ID)
    WHERE Withdrawal_ID IS NOT NULL AND Voided_Date IS NULL;
GO

CREATE TABLE FormR_Payments (
    FormR_No NVARCHAR(20) NOT NULL
        CONSTRAINT FK_FormR_Payments_FormR FOREIGN KEY REFERENCES FormR_Serials(FormR_No),
    Payment_ID NVARCHAR(20) NOT NULL
        CONSTRAINT FK_FormR_Payments_Payment FOREIGN KEY REFERENCES Payments(Payment_ID),
    CONSTRAINT PK_FormR_Payments PRIMARY KEY (FormR_No, Payment_ID)
);
GO

CREATE INDEX IX_FormR_Payments_Payment ON FormR_Payments (Payment_ID);
GO

-- --------------------------------------------------------------------
-- STEP 2: trg_FormR_Serials_Validate
-- --------------------------------------------------------------------
CREATE TRIGGER trg_FormR_Serials_Validate
ON FormR_Serials
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Numbers are never deleted: void instead.
    IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)
        THROW 51420, 'A Form R serial can''t be deleted. Void it instead, so the numbers run without gaps.', 1;

    -- Separation of duties: only the Treasurer or Deputy Treasurer issues.
    IF EXISTS (
        SELECT 1 FROM inserted i
        LEFT JOIN deleted d ON d.FormR_No = i.FormR_No
        LEFT JOIN Ref_Officials o ON o.OfficialID = i.Issued_By
        WHERE d.FormR_No IS NULL
          AND ISNULL(o.Role, '') NOT IN ('Treasurer', 'Deputy Treasurer'))
        THROW 51421, 'Only the Treasurer or Deputy Treasurer can issue a Form R serial.', 1;

    -- No gaps: in every year touched, the highest serial equals the
    -- number of serials (they're unique and positive, so 1..N exactly).
    IF EXISTS (
        SELECT s.Serial_Year
        FROM FormR_Serials s
        WHERE s.Serial_Year IN (SELECT Serial_Year FROM inserted)
        GROUP BY s.Serial_Year
        HAVING MAX(s.Serial_Seq) <> COUNT(*))
        THROW 51422, 'Form R serials must run without gaps within a year.', 1;

    -- Once issued, the serial itself can't be changed.
    IF EXISTS (
        SELECT 1 FROM inserted i
        INNER JOIN deleted d ON d.FormR_No = i.FormR_No
        WHERE i.Form_Date <> d.Form_Date
           OR ISNULL(i.Withdrawal_ID, '') <> ISNULL(d.Withdrawal_ID, '')
           OR i.Total_At_Issue <> d.Total_At_Issue
           OR i.Issued_By <> d.Issued_By
           OR i.Issued_Date <> d.Issued_Date)
        THROW 51423, 'An issued Form R can''t be changed. Void it and issue a new one.', 1;

    -- Voiding is final.
    IF EXISTS (
        SELECT 1 FROM inserted i
        INNER JOIN deleted d ON d.FormR_No = i.FormR_No
        WHERE d.Voided_Date IS NOT NULL
          AND (i.Voided_Date IS NULL OR i.Voided_Date <> d.Voided_Date
               OR i.Voided_By <> d.Voided_By OR i.Void_Reason <> d.Void_Reason))
        THROW 51424, 'A voided Form R stays voided.', 1;

    IF EXISTS (
        SELECT 1 FROM inserted i
        INNER JOIN deleted d ON d.FormR_No = i.FormR_No
        LEFT JOIN Ref_Officials o ON o.OfficialID = i.Voided_By
        WHERE d.Voided_Date IS NULL AND i.Voided_Date IS NOT NULL
          AND ISNULL(o.Role, '') NOT IN ('Treasurer', 'Deputy Treasurer'))
        THROW 51425, 'Only the Treasurer or Deputy Treasurer can void a Form R.', 1;

    -- A new serial can't be born voided.
    IF EXISTS (
        SELECT 1 FROM inserted i
        LEFT JOIN deleted d ON d.FormR_No = i.FormR_No
        WHERE d.FormR_No IS NULL AND i.Voided_Date IS NOT NULL)
        THROW 51426, 'A new Form R can''t be voided when issued.', 1;
END;
GO

-- --------------------------------------------------------------------
-- STEP 3: trg_FormR_Payments_Validate
-- --------------------------------------------------------------------
CREATE TRIGGER trg_FormR_Payments_Validate
ON FormR_Payments
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51430, 'The payments on an issued Form R can''t be changed. Void it and issue a new one.', 1;

    -- Only on a live Form R that isn't tied to a withdrawal.
    IF EXISTS (
        SELECT 1 FROM inserted i
        INNER JOIN FormR_Serials s ON s.FormR_No = i.FormR_No
        WHERE s.Withdrawal_ID IS NOT NULL OR s.Voided_Date IS NOT NULL)
        THROW 51431, 'Payments can be listed only on a live Form R that isn''t for a withdrawal.', 1;

    -- Payments funded by a withdrawal belong to that withdrawal's Form R.
    IF EXISTS (
        SELECT 1 FROM inserted i
        WHERE EXISTS (SELECT 1 FROM WithdrawalPayments wp WHERE wp.Payment_ID = i.Payment_ID))
        THROW 51432, 'This payment was funded by a withdrawal: it goes on that withdrawal''s Form R.', 1;

    -- Expense payments only (income has its own Form Q).
    IF EXISTS (
        SELECT 1 FROM inserted i
        WHERE NOT EXISTS (
            SELECT 1 FROM PaymentAllocations pa
            INNER JOIN Vouchers v ON v.Voucher_ID = pa.Voucher_ID
            WHERE pa.Payment_ID = i.Payment_ID AND v.Transaction_Type = 'Expense'))
        THROW 51433, 'Only expense payments go on a Form R.', 1;

    -- At most one live Form R per payment.
    IF EXISTS (
        SELECT fp.Payment_ID
        FROM FormR_Payments fp
        INNER JOIN FormR_Serials s ON s.FormR_No = fp.FormR_No
        WHERE s.Voided_Date IS NULL
          AND fp.Payment_ID IN (SELECT Payment_ID FROM inserted)
        GROUP BY fp.Payment_ID
        HAVING COUNT(*) > 1)
        THROW 51434, 'This payment is already on another Form R.', 1;
END;
GO
