namespace Nabster.Reporting.Reports.Spend.Models;

public class SpendReportModel
{
    public string BudgetName { get; set; } = string.Empty;
    public string MonthName { get; set; } = string.Empty;
    public List<SpendCategoryModel> Categories { get; set; } = [];
    public decimal Total => Categories.Sum(c => c.Total);
}
