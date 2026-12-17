using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using UASU_VoucherApprovals.Models;
using UASU_VoucherApprovals.Services;

namespace UASU_VoucherApprovals.Pages.FormRSerials;

// TreasuryAdmin only, like every page that creates a record. Issuing a
// serial changes no money figure - it only fixes the number a Form R is
// filed under and the cash book line it appears as (SQL/042).
// trg_FormR_Serials_Validate re-checks the role in the database.
[Authorize(Policy = "TreasuryAdmin")]
public class IndexModel : PageModel
{
    private readonly IFormRSerialService _service;

    public IndexModel(IFormRSerialService service)
    {
        _service = service;
    }

    public FormRWorkbook Workbook { get; set; } = new();

    [TempData]
    public string? StatusMessage { get; set; }
    public string? ErrorMessage { get; set; }

    private string CurrentOfficialId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    public async Task OnGetAsync()
    {
        Workbook = await _service.BuildWorkbookAsync();
    }

    public Task<IActionResult> OnPostIssueAsync(string key) =>
        RunAsync(async () =>
        {
            var issued = await _service.IssueAsync(new[] { key }, CurrentOfficialId);
            return $"Form R {issued[0]} issued.";
        });

    public Task<IActionResult> OnPostIssueAllAsync() =>
        RunAsync(async () =>
        {
            var workbook = await _service.BuildWorkbookAsync();
            var issued = await _service.IssueAsync(workbook.Pending.Select(g => g.Key).ToList(), CurrentOfficialId);
            return issued.Count == 1
                ? $"Form R {issued[0]} issued."
                : $"{issued.Count} Form Rs issued, {issued[0]} to {issued[^1]}.";
        });

    public Task<IActionResult> OnPostVoidAsync(string formRNo, string reason) =>
        RunAsync(async () =>
        {
            await _service.VoidAsync(formRNo, CurrentOfficialId, reason);
            return $"Form R {formRNo} voided. Its withdrawal or payments are waiting for a new serial.";
        });

    private async Task<IActionResult> RunAsync(Func<Task<string>> action)
    {
        try
        {
            StatusMessage = await action();
            return RedirectToPage();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            ErrorMessage = ex.Message;
            Workbook = await _service.BuildWorkbookAsync();
            return Page();
        }
    }
}
