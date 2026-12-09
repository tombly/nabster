using Nabster.Reporting.Extensions;
using Nabster.Reporting.Reports.Spend.Models;
using NPOI.SS.UserModel;
using NPOI.SS.Util;
using NPOI.XSSF.UserModel;

namespace Nabster.Reporting.Reports.Spend;

public static class SpendToExcel
{
    public static byte[] ToExcel(this SpendReportModel report)
    {
        var workbook = new XSSFWorkbook();
        foreach (var category in report.Categories)
            CreateSheet(workbook, report, category);
        return workbook.ToByteArray();
    }

    private static ISheet CreateSheet(XSSFWorkbook workbook, SpendReportModel report, SpendCategoryModel category)
    {
        var sheet = workbook.CreateSheet(CreateUniqueSheetName(workbook, category.CategoryName));
        var rowCount = 0;

        CreateTitleRow(sheet, rowCount++, $"Spend Report - {report.BudgetName} - {category.CategoryName} - {report.MonthName}");
        foreach (var group in category.Groups.OrderBy(g => g.MemoPrefix))
        {
            CreateGroupTitleRow(sheet, rowCount++, group.MemoPrefix);
            foreach (var transaction in group.Transactions)
                CreateTransactionRow(sheet, rowCount++, transaction);
            CreateGroupTotalRow(sheet, rowCount++, group.Total);
        }
        sheet.CreateRow(rowCount++);
        CreateReportTotalRow(sheet, rowCount++, category.Total);

        var columnCount = 0;
        sheet.SetColumnWidth(columnCount++, 11000);
        var columnEnumerator = sheet.GetEnumerator();
        while (columnEnumerator.MoveNext())
            sheet.SetColumnWidth(columnCount++, 4500);

        return sheet;
    }

    /// <summary>
    /// Excel limits sheet names to 31 characters and disallows some characters
    /// (e.g. ':' in "Insurance : Renters"), so names are sanitized and de-duplicated.
    /// </summary>
    private static string CreateUniqueSheetName(XSSFWorkbook workbook, string categoryName)
    {
        var baseName = WorkbookUtil.CreateSafeSheetName(categoryName);
        var name = baseName;
        for (var i = 2; workbook.GetSheet(name) != null; i++)
        {
            var suffix = $" ({i})";
            name = baseName[..Math.Min(baseName.Length, 31 - suffix.Length)] + suffix;
        }
        return name;
    }

    private static IRow CreateTitleRow(ISheet sheet, int rowCount, string title)
    {
        var row = sheet.CreateRow(rowCount);
        row.CreateCell(0).SetCellValue(title);
        row.ApplyStyle(sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook, true));
        return row;
    }

    private static IRow CreateGroupTitleRow(ISheet sheet, int rowCount, string memoPrefix)
    {
        var row = sheet.CreateRow(rowCount);
        row.CreateCell(0).SetCellValue(memoPrefix);
        row.ApplyStyle(sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook, true));
        return row;
    }

    private static IRow CreateTransactionRow(ISheet sheet, int rowCount, SpendTransactionModel transaction)
    {
        var row = sheet.CreateRow(rowCount);
        row.CreateCell(0).SetCellValue(transaction.Description);
        row.CreateCell(1).SetCellValue(transaction.Date.DateTime);
        row.CreateCell(2).SetCellType(CellType.Numeric);

        row.Cells[2].SetCellValue((double)transaction.Amount);

        row.Cells[0].CellStyle = sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook);
        row.Cells[1].CellStyle = sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook).AddDateStyle(sheet.Workbook);
        row.Cells[2].CellStyle = sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook).AddCurrencyStyle(sheet.Workbook);

        return row;
    }

    private static IRow CreateGroupTotalRow(ISheet sheet, int rowCount, decimal total)
    {
        var row = sheet.CreateRow(rowCount);
        row.CreateCell(0);
        row.CreateCell(1).SetCellValue("Total");

        row.CreateCell(2).SetCellType(CellType.Numeric);
        row.Cells[2].SetCellValue((double)total);
        row.ApplyStyle(sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook, true).AddCurrencyStyle(sheet.Workbook));

        return row;
    }

    private static IRow CreateReportTotalRow(ISheet sheet, int rowCount, decimal total)
    {
        var row = sheet.CreateRow(rowCount);
        row.CreateCell(0);
        row.CreateCell(1).SetCellValue("Report Total");

        row.CreateCell(2).SetCellType(CellType.Numeric);
        row.Cells[2].SetCellValue((double)total);
        row.ApplyStyle(sheet.Workbook.CreateCellStyle().AddFontStyle(sheet.Workbook, true).AddCurrencyStyle(sheet.Workbook));

        return row;
    }
}