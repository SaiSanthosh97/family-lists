# TD-02 Lists and months

Ported to `Core.Lists` from the web version's tested logic (`period.ts`, `rollover.ts`, `productNames.ts`).

## Model
- `ShoppingList`: a monthly grocery list or a to-do list, in one group.
- `MonthList`: one month (`YYYY-MM`) of a monthly list.
  - Status: **Draft** (being reviewed) → **Final** (shopping) → **Shopped** (after a bill, or "Done, no bill").
  - An optional manual total.
- `ListItem`:
  - name, quantity, unit, notes;
  - *included* (needed this month) and *bought* (in the cart);
  - source: **Carried** from last month, **Added** by hand, or found on a **Bill**;
  - *skipped last month*, price, position.

To-do items have no month.

## Starting a month (rollover)
`Rollover.BuildCarryOver` takes the most recent month's items:
- everything comes forward, including what was found on the bill;
- items marked *not needed* last month still come forward, but are flagged and listed last;
- duplicate names (after normalising) collapse into one;
- prices and ticks are not copied, because spending is tracked per month.

**Converging ids (C-002).**
- The month's id is `Ids.Derive("month", listId, period)`.
- Each carried item's id is `Ids.Derive("item", monthId, normalisedName)`, the first 128 bits of a SHA-256.
- These records get the fixed version `Seeds.Version` (HLC `1/0/seed`), which any real edit beats.

So two phones that start the same month offline produce identical records, and sync has nothing to merge.

## Expense lists (C-012)
An expense list (`ListKind.Expenses`) has months like a grocery list, and reuses the same records:

| Grocery meaning | Expense meaning |
|---|---|
| `Price`: what it cost | the amount |
| `Bought`: in the cart | paid |
| `Included` off: not needed | not due this month |
| — | `DueDay`: day of the month it's due (1–31), optional |
| `SkippedLast` | turned off last month |
| — | `UnpaidLast`: due last month, never marked paid |

The month's status (Draft / Final / Shopped) isn't used.

**Starting a month.** `Rollover.BuildExpenseCarryOver` copies every expense from the most recent earlier month (not necessarily the one just before) with its amount, due day and notes, unpaid. Unpaid ones get `UnpaidLast`; ones turned off come back with `SkippedLast`, listed last. Names collapse only when they're the same apart from case and spacing (`Rollover.Key`): "Car loan" and "Car loans" can be two loans, so the product-name rules aren't used. Ids are derived and versions seeded as for groceries (C-002).

**Bringing in what's missing.** `ListService.MissingFromPreviousAsync` / `CarryMissingAsync` copy into a started month what the month before has and it doesn't, e.g. an expense added to October after November was started. They use the same derived ids and seed versions, so two phones doing it end up with one copy. An expense deleted from this month on purpose isn't brought back: its derived id is already there, deleted. The app offers this on expense lists only.

**Numbers.** `Expenses.Summarize` gives total (due this month), paid, left and the overdue count. Overdue means due this month, unpaid and past its due date; a due day past the month's end means its last day; without a due day, only once the month is over. `SpendingService` gives an expense list's months as the sum of their due expenses (source `Expenses`), and each expense's amount over time.

**Quick add.** `Expenses.ParseQuickAdd` reads "Rent 15000", "Electricity ₹1,240.50", "Maid - 3000/-" and "15000 rent". "Vitamin B12" stays a name.

**Sync.** Items with a due day outside 1–31 are refused. A phone on 0.1.x can't read the new list kind, so it refuses the list and keeps its months and items hidden. After updating, it gets the list the next time the list record is sent again: when someone renames it, or when that phone catches up after being away (TD-01). So update every phone before making an expense list.

## Product names
`ProductNames` normalises names: lower case, punctuation and unit words removed, singular. It scores similarity by how many words two names share. It is used to match bill lines to list items and to group a product's price history.

## Importing a note (C-011)
Notes apps share plain text. Google Keep writes a checklist as `☐ Milk` / `☑ Eggs` under the title, and also puts the title in the share's subject. Samsung Notes and others use bullets, dashes, numbers or nothing, and Samsung Notes can also share a `.txt` file.

`NoteImport.Parse`:
- **Title:** the first line counts as the title when it has no checkbox or bullet while most other lines do, or when an empty line follows it.
- **Markers removed:** checkboxes (`☐ ☑ □ ✓ [ ] [x]`…), bullets (`- * • ○`…) and numbering (`1.` `2)`).
- **Ticked lines:** lines ticked in the note are marked as done.
- **Quantities:** "3 onions", "3x onions", "onions x3", "onions - 3", "onions (3)" and "onions: 3" are read as quantities. "Rice 5kg" and "Vitamin B12" stay as names.
- **Commas:** a single line with commas is split.
- **Clean-up:** lines without letters and duplicates (same normalised name) are dropped. At most 300 lines are read, and names are cut at 120 characters.

**The app:**
- **Share target:** the app accepts `text/plain` shares, and shared files that are plain text.
- **Opening Import:** the Import screen opens straight away. If the app was closed, it opens once the Lists screen has loaded.
- **Destination:** the list named like the note is chosen first, otherwise the first monthly list.
- **Starting unticked:** lines already on that list (or its open month), or ticked in the note.
- **Monthly lists:** items go into the open month. If the newest month is already shopped or older than this month, the next month is started.

## Tests
`tests/Core.Lists.Tests` covers:
- periods, including year ends and bad input;
- rollover: skipped items, bill items, duplicates, and the same keys on every phone;
- expenses: amounts and due days carried, unpaid and skipped flags, exact-name duplicates, totals, overdue, due days in short months, the add box;
- name matching, including not forcing a match between unrelated products;
- notes as Keep, Samsung Notes and other apps share them: titles, checkboxes, bullets, numbering, quantities, commas, duplicates, and empty or huge input.

The services are tested through real storage in `Storage.Sqlite.Tests`, and across phones in `Core.Sync.Tests`.

**Deleting a month or a list.** `ListService.DeleteMonthAsync` deletes one month and its items (tombstones); the list and its other months stay. Starting that month again reuses the derived ids, so `StartMonthAsync` stamps real versions instead of the seed version when a deleted month record exists, or the deletion would win on the other phones. `DeleteListAsync` only marks the list deleted; its months and items are kept, and `RestoreListAsync` ("Recently deleted" on the Lists tab) brings it all back with a newer version.
