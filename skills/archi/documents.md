# Word and Excel files

`document` writes a `.docx` or an `.xlsx` from your data and reads it back to compare.

```json
{"path": "C:\\project\\windows.xlsx", "blocks": [
  {"heading": "Windows"},
  {"table": {"columns_mm": [25, 60, 25], "rows": [
    ["Mark", "Size, mm", "Count"],
    ["W-1", "1500 x 1400", 4],
    ["W-2", "1200 x 1400", 2],
    [{"value": "Total", "colspan": 2, "bold": true}, {"formula": "=SUM(C3:C4)"}]]}}
]}
```

## Blocks

Each block has one of: `heading` (with `level` 1 to 3), `text`, `list` (with `numbered`), `table`, `picture` (with `width_mm`), `sheet` (Excel only, begins a new sheet), `contents: true` (Word only, a table of contents).

`caption` of a table or a picture is numbered by the program: `Table 1. …`, `Figure 1. …`. Do not write the number yourself.

## Tables

- A cell is a text, a number, `null`, or an object with `value` or `formula`, `format`, `colspan`, `rowspan`, `bold`, `align`.
- Every row has to fill all columns. Places covered by a merged cell are left out.
- `header_rows` says how many first rows are the head, 1 by default. Word repeats them on every page.

## Excel

- Every heading, text and list item takes one row, a caption takes one too, and tables follow without empty rows. The reply tells in `tables` where each table begins. In the example the heading is row 1, the head of the table row 2, the data rows 3 and 4.
- Formulas are in English with commas: `=ROUND(B3*1.05,2)`. They are counted by Excel when the file is opened, not by the program.

## Word

- There are no formulas, so write the numbers.
- The table of contents gets its page numbers when Word opens the file and asks to update the fields.

A file that is there already is replaced only with `replace: true`. A schedule of the model goes to Excel directly with `export.table`.
