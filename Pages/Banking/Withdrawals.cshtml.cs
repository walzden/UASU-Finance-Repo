using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using UASU_VoucherApprovals.Models;
using UASU_VoucherApprovals.Services;
using UASU_VoucherApprovals.Utilities;

namespace UASU_VoucherApprovals.Pages.Banking;

[Authorize(Policy = "TreasuryAdmin")]
public class WithdrawalsModel : PageModel
{
    private readonly IBankingService _bankingService;

    public WithdrawalsModel(IBankingService bankingService)
    {
        _bankingService = bankingService;
    }

    [BindProperty]
    public BankWithdrawalInputModel Input { get; set; } = new();

    // Unused cash deposited back into the bank (SQL/044). Not a
    // [BindProperty]: OnPostReturnAsync binds it itself, so a withdrawal
    // post never validates the deposit form and vice versa.
    public WithdrawalReturnInputModel ReturnInput { get; set; } = new();

    public IEnumerable<WithdrawalListRow> Withdrawals { get; set; } = Enumerable.Empty<WithdrawalListRow>();
    public IEnumerable<WithdrawalReturnRow> Returns { get; set; } = Enumerable.Empty<WithdrawalReturnRow>();
    public IEnumerable<SimpleOption> WithdrawalsWithCash { get; set; } = Enumerable.Empty<SimpleOption>();

    public string? StatusMessage { get; set; }
    public bool StatusIsError { get; set; }

    // Which form a failed post came from, so the page can re-open it.
    public bool ReturnFormFailed { get; set; }

    private string CurrentOfficialId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    public async Task OnGetAsync()
    {
        StatusMessage = TempData[SavedMessageKey] as string;
        StatusIsError = TempData[SavedIsErrorKey] as bool? ?? false;
        await LoadAsync();
    }

    // Set just before the post-save redirect, shown once by OnGetAsync.
    private const string SavedMessageKey = "WithdrawalSaved";
    private const string SavedIsErrorKey = "WithdrawalSavedIsError";

    private async Task LoadAsync()
    {
        Withdrawals = await _bankingService.GetWithdrawalsAsync();
        Returns = await _bankingService.GetReturnsAsync();
        WithdrawalsWithCash = await _bankingService.GetWithdrawalsWithBalanceAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            await LoadAsync();
            return Page();
        }

        try
        {
            var withdrawalId = await _bankingService.CreateWithdrawalAsync(Input);

            // Post/Redirect/Get: a Refresh reloads the page instead of
            // recording the withdrawal again.
            TempData[SavedMessageKey] = $"Withdrawal {withdrawalId} recorded.";
            return RedirectToPage();
        }
        catch (SqlException ex)
        {
            StatusIsError = true;
            StatusMessage = ex.Message;
        }

        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostReturnAsync()
    {
        // Input is a [BindProperty], so it was bound (and failed
        // validation) from this post too: start again with only this form.
        ModelState.Clear();
        if (!await TryUpdateModelAsync(ReturnInput, nameof(ReturnInput)))
        {
            ReturnFormFailed = true;
            await LoadAsync();
            return Page();
        }

        try
        {
            var returnId = await _bankingService.RecordReturnAsync(ReturnInput, CurrentOfficialId);
            TempData[SavedMessageKey] =
                $"Deposit {returnId} recorded: Sh.{ReturnInput.Amount:N2} of unused cash from {ReturnInput.Withdrawal_ID} banked on {ReturnInput.Return_Date:d MMM yyyy}.";
            return RedirectToPage();
        }
        catch (SqlException ex)
        {
            ReturnFormFailed = true;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            ReturnFormFailed = true;
            StatusIsError = true;
            StatusMessage = ex.Message;
        }

        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteReturnAsync(string returnId)
    {
        try
        {
            var deleted = await _bankingService.DeleteReturnAsync(returnId);
            TempData[SavedMessageKey] = deleted ? $"Deposit {returnId} removed." : $"Deposit {returnId} was not found.";
            TempData[SavedIsErrorKey] = !deleted;
        }
        catch (SqlException ex)
        {
            TempData[SavedMessageKey] = ex.Message;
            TempData[SavedIsErrorKey] = true;
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnGetExportCsvAsync()
    {
        var rows = await _bankingService.GetWithdrawalsAsync();
        var csv = CsvExport.Build(
            new[] { "Withdrawal", "Date", "Reference", "Bank Account", "Amount", "Allocated to Payments", "Charges", "Returned to Bank", "Remaining" },
            rows.Select(w => new object?[]
            {
                w.Withdrawal_ID, w.Withdrawal_Date, w.Reference_No, w.Bank_Account,
                w.Amount, w.Allocated, w.Charges, w.Returned, w.Remaining
            }));

        return File(csv, "text/csv", "BankWithdrawals.csv");
    }
}
