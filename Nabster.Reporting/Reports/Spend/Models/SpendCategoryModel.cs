namespace Nabster.Reporting.Reports.Spend.Models;

public class SpendCategoryModel
{
    public string CategoryName { get; set; } = string.Empty;
    public List<SpendGroupModel> Groups { get; set; } = [];
    public decimal Total => Groups.SelectMany(g => g.Transactions).Sum(t => t.Amount);
}
