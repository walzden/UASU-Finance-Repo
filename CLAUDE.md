# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

There is no `.sln` file and no test project — build/run directly against the web project.

```bash
dotnet restore
dotnet build
dotnet run
```

Visit `https://localhost:5001` (or whatever port `dotnet run` prints; see `Properties/launchSettings.json`).

`Tools/HashPasswordCli` is a separate console project used only to hash a password for manually seeding the first login (see Setup below). It's excluded from the main project's compile (`UASU_VoucherApprovals.csproj` has `<Compile Remove="Tools/**/*.cs" />`) because both projects would otherwise conflict on having their own `Program.cs` entry point:

```bash
cd Tools/HashPasswordCli
dotnet run
```

No test suite, linter, or formatter is configured in this repo.

## Architecture

ASP.NET Core 8 Razor Pages app, backed by SQL Server (`UASU_Finance_01`/`UASU_Finance_Web`) via Dapper — no EF Core, no ORM migrations. This app is the only thing that talks to SQL Server; nothing outside it ever sees a connection string.

```
Browser --HTTPS--> Razor Pages app
                      |-- cookie auth + role claims
                      |-- Services/ (Dapper, raw SQL)
                      v
                  SQL Server (UASU_Finance_01 / UASU_Finance_Web)
                      |-- same role rules re-checked by triggers
```

### Layers

- **`Data/DbConnectionFactory.cs`** — the only place a `SqlConnection` is constructed, from the `UasuFinance` connection string in `appsettings.json`. Services open a connection per call and let `using`/Dapper dispose it.
- **`Services/`** — one service per domain area (`AuthService`, `VoucherService`, `ReportService`, `DebtService`, `BankingService`), each an interface + implementation registered as Scoped in `Program.cs`. All data access is raw SQL strings via Dapper (`QueryAsync`/`ExecuteAsync`/`ExecuteScalarAsync`), not a repository/unit-of-work abstraction. IDs (`Voucher_ID`, `Payment_ID`, `Debt_ID`, `Withdrawal_ID`, `Charge_ID`) are server-generated in SQL via sequence-backed `DEFAULT` expressions, retrieved with `OUTPUT INSERTED.<col>` rather than a follow-up query.
- **`Models/`** — plain request/response shapes and Razor Page `InputModel`s with `[Required]`/`[Range]`/`[MaxLength]` data annotations. Validation here is a UX nicety (friendly error before submit) that mirrors, but does not replace, constraints enforced in SQL.
- **`Pages/`** — one folder per feature area, each `.cshtml` + `.cshtml.cs` code-behind `PageModel`. Handlers follow the pattern: call into a service, catch `SqlException` from a trigger and surface `ex.Message` back to the user as a status banner (see `Pages/Approvals/Index.cshtml.cs`), then re-render.

### Authorization — enforced twice on purpose

Two ASP.NET Core policies, registered in `Program.cs`, gate what each of the four officer roles can reach:

- **`Approvers`** (Chairman, Chapter Secretary) — approval only. They can also read Reports (open to any logged-in user) but have no route to create a voucher, debt, payment, acknowledgement, or login.
- **`TreasuryAdmin`** (Treasurer, Deputy Treasurer) — every creation/admin page (New Voucher, New Debt, Record Payment, Acknowledge Receipt, Add Logins).
- **`VoucherApprovers`** (all four) — the Approvals page. Since `SQL/043`, ONE sign-off from the Chairman or the Chapter Secretary fully approves an ordinary voucher. A voucher paying the Chairman or the Chapter Secretary also needs a countersign from the treasury officer who did not prepare it (`Vouchers.Created_By`; either one when it is NULL, i.e. created before 043); the payee may give the Chairman/Chapter Secretary sign-off themselves. Treasury officers countersign nothing else and never their own vouchers. Vouchers approved under the old two-signature rule stay approved. Every voucher insert must set `Created_By` to the signed-in official.

The nav bar/home page hiding links a role can't use is a convenience, not the security boundary — the `[Authorize(Policy = ...)]` attribute on each `PageModel` is what actually enforces it.

**The same separation-of-duties rule is re-checked independently at the database layer** by triggers (`trg_Voucher_Approvals_Validate`, `VoucherApprovalStatus.FullyApproved`, `trg_PaymentAllocations_RequireApproval`), so it holds even if a bug in the app layer, or some other future caller, tries to write to the database directly. When adding a new mutating operation, expect a matching trigger may reject it with a `SqlException` — catch it and surface `ex.Message` rather than letting it raise as an unhandled error, matching the existing pattern in every `OnPost*` handler.

A global middleware in `Program.cs` (after `UseAuthorization`, before `MapRazorPages`) force-redirects any authenticated request to `/Account/ChangePassword` while the `MustChangePassword` claim is `true`, except that page and `/Account/Logout` — this runs on every request, not just immediately after login, so a direct URL can't bypass it.

### Data model touchpoints worth knowing before changing a Service

- `VoucherPaymentEligible`, `DebtSummary`, `BankReconciliation`, and `PaymentsAwaitingAcknowledgement` are SQL views that services deliberately read from instead of recomputing the same logic in C# — e.g. `GetFullyApprovedUnpaidVouchersAsync` reads `VoucherPaymentEligible` so its results can never drift from what `trg_PaymentAllocations_RequireApproval` actually allows. Prefer extending a view over duplicating its logic in a new query.
- `Vouchers.Is_Legacy` marks vouchers paid before this approval workflow existed; they're excluded from approval queues and treated as pre-approved for payment eligibility. Never set it from application code — it's only set by the one-time backfill in `SQL/002_LegacyVoucherExemption.sql`.
- Creating a voucher against an existing debt (`VoucherInputModel.Debt_Link` set) makes `VoucherService.CreateVoucherAsync` override the submitted payee fields with the debt's own creditor — the debt is authoritative over whatever the form said.
- Cash floats (`SQL/032`, `CashFloatService`, `Pages/Floats/`) never post to the books themselves: receipts reach the cash book only by being retired onto ordinary Expense vouchers (payee = the custodian, one per budget line), approved as usual, then settled as a Cash payment linked to the float's withdrawal (the vouchers share a payee, so one payment). `fn_CashFloatPosition(@AsOf)` is the one definition of a float's position — the float pages, the withdrawal "free" balance and Monthly Certification all read it, so extend it rather than recomputing. Retirement vouchers name the custodian as payee only as a bookkeeping device, so Official Totals leave them out (`OfficialReimbursementVouchers`, `SQL/040`); the real payees are the receipts' `Vendor`.
- Official Totals count only what an official was actually paid. `OfficialReimbursementVouchers` (`SQL/039`-`041`) is the one list of vouchers left out: advances (BUD-020/021), vouchers settling a debt with `Debt_Register.Is_Reimbursement = 1` (set by the New Debt form's Reimbursement tick box, officials only: an official paid for something on the union's behalf; the voucher stays on its real budget line, e.g. Meals), and float retirements. Don't recode a reimbursement to BUD-021 — that's for repaying cash an official lent the union.
- Voided vouchers (`SQL/033`, `Vouchers.Voided_Date`/`Voided_By`/`Void_Reason`, `Current_Status = 'Voided'`) are how a duplicate or mistaken voucher is killed — never `DELETE` a voucher, since numbers must run without gaps. Voiding is final and only allowed while the voucher has no payment, no approval that stands (approved but not rejected — `SQL/036`), and isn't a cash float retirement voucher (those are rejected instead). Anywhere the code asks "is this voucher still live?" it must exclude **both** rejected (`Voucher_Approvals.Approval_Status = 'Rejected'`) and voided (`Voided_Date IS NOT NULL`) — e.g. the Bulk/Honoraria/Pay Debts "already has a voucher" checks and `trg_VoucherDebts_Validate`. `VoucherPaymentEligible` already excludes voided.
- `Vouchers` has an INSERT trigger (`trg_Vouchers_DebtNotOverCommitted`), so any `INSERT INTO Vouchers` must use `OUTPUT INSERTED.Voucher_ID INTO @Inserted` then `SELECT` from the table variable — SQL Server rejects a bare `OUTPUT` on a table with an enabled trigger. The same applies to any other table that gains an INSERT trigger (`PaymentCharges` already does this).
- `fn_DebtCommitments()` (`SQL/035`) is the one definition of how much of each debt is already on a live voucher (paid or not). New Voucher's debt dropdown lists only debts with something left to raise, and `trg_Vouchers_DebtNotOverCommitted` refuses any voucher that would take a debt past `Total_Owed` (instalments are fine).
- New Voucher redirects after a successful save (Post/Redirect/Get) and warns about possible duplicates (`VoucherService.FindPossibleDuplicatesAsync`: same payee and type, plus the same amount within 30 days or the same description) until the Treasurer ticks a confirmation. Forms marked `data-submit-once` (`wwwroot/js/submit-once.js`) ignore a second submit.
- The `SQL/` folder is an ordered set of migration scripts (`001`...`044`), applied manually against SQL Server — there's no migration runner. Read each script's own header comments before running it; several are conditional (e.g. `002` only applies if legacy pre-workflow vouchers exist) or require running sections in a specific order (`004`).
- `VoucherService.RecordPaymentAsync(PaymentInputModel)` settles one or more approved vouchers with **one payment per payee** — `PaymentInputModel.Voucher_IDs` is a list; vouchers with the same payee (category + official/supplier link, or the trimmed one-time payee name) share one `Payments` row with a `PaymentAllocations` row per voucher, each for its full `Amount` (looked up server-side), and each payment gets its own `WithdrawalPayments` row if a withdrawal is linked. All payments share the form's mode/reference/description, and it returns one `RecordedPayment` per payee. Everything runs in one real `SqlTransaction`, so one voucher failing a trigger rolls back the whole batch.
- Unused withdrawn cash deposited back into the bank is a `BankWithdrawalReturns` row (`SQL/044`, Withdrawals page, `RTB-` numbers): a contra entry, never income. `BankReconciliation.UnallocatedBalance` nets it off (`TotalReturned`), so a withdrawal balances as Allocated + Charges + Returned + Remaining. `CertificationService.GetBookBalancesAsync` and both cash books move it Cash to Bank on `Return_Date`. Any new cash/bank balance calculation must include it. Only free cash can be banked (not paid out, charged, already banked or out in a cash float), and never in a certified month. The app checks first (`BankingService.RecordReturnAsync`) so a refusal doesn't use up a number; `trg_BankWithdrawalReturns_Validate` enforces the same rules.
- `Payments.Payment_Date` is what the cash book and Monthly Certification read, so it must be the day the money actually left, not the day it was typed in. Record a Payment takes a "Date paid" (`PaymentInputModel.Payment_Date`, blank = today); `ValidatePaymentDateAsync` refuses a future date, a date before the linked withdrawal, and any date in or before the latest certified month (balances are cumulative, so it would change certified figures). Cash float settlements are deliberately dated when settled — that's when float spending reaches the books.

### Login bootstrapping

`Pages/Account/SeedDefaultLogins` is a permanent (not one-time) in-app tool: signed-in users can create logins for the current Chairman/Chapter Secretary/Treasurer/Deputy Treasurer from `Ref_Officials`, with a shared default password (`MustChangePassword = 1`, forced change on first login). It never touches an existing login. For the very first account in a brand-new database, or a role outside that fixed list, use `Tools/HashPasswordCli` to hash a password by hand and `INSERT` it directly.
