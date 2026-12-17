# DataBridge 0.5 for Windows x64

## Desktop application

Open DataBridge-Desktop.exe. The portable WPF interface embeds the Rust worker. No console or installer is required. Use Add files or drop multiple files, select a source and click Inspect source. Click a table to see eight sample rows, uncheck tables to exclude them, select CSV or Excel and choose a writable destination. Export files runs the entire queue. Inspect again resets that source's selection. Each inspection and export opens a fresh snapshot. Stop is cooperative and may wait for archive or database operations to complete. Earlier completed folders remain.

For encrypted ZIP files enter the known password before inspection and export. Clear empties the queue and password. The same password applies to all ZIP files in a batch. Passwords can exist in process memory. Use only trusted files and a private working environment.

## Coverage

- SQLite and single-database ZIP files use the native reader. Unencrypted single-database 7Z, TAR and GZip were also tested with 7-Zip installed under C:\Program Files\7-Zip. RAR uses that path but has no fixture test.
- CSV, TSV and PSV use UTF-8, a unique nonblank header and text values. Malformed quotes and blank records are rejected. Quote an empty single-column field. Check imported row counts against your source.
- SQL files require SQLite semantics and a UTF-8 dump under 128 MiB. Imports run in a temporary database with an authorizer restricting operations. Use only trusted SQLite scripts. Other SQL dialects may parse differently and lose information. Use native engines for those.
- For known fixed-width BAC, DAT or BIN files place a matching layout beside the file. For example, ledger.bac with ledger.layout.json containing [["code",3,"text"],["payload",8,"bytes"]] reads repeating 11-byte records. No header, delimiters or padding removal. Text is UTF-8. A supplied layout takes precedence over signature detection. An incorrect layout can produce incorrect rows.
- GUI only. DBF preview was tested using a simple dBASE file. Access and DBF require matching x64 Microsoft ODBC drivers. Connect via ODBC accepts an existing named DSN configured for read-only access. MySQL, Firebird, PostgreSQL and other servers require compatible drivers and a consistent database snapshot. DSN compatibility and Access have not been verified. Drivers may omit objects, convert values or lack transaction consistency. Scalar values become invariant text, binary stays binary and NULL stays NULL.
- Desktop backup imports use a new private LocalDB instance per job. A missing engine starts Microsoft LocalDB setup. Accept installation only if you agree to the Microsoft terms. BACPAC imports also fetch Microsoft SqlPackage. Downloaded packages are checked against pinned SHA-256 hashes. The first run can require internet and installer approval. The engine stays installed. Only trusted single full backups compatible with the installed engine are supported. LocalDB is not a security sandbox. Cleanup is attempted even on error, but a crash may leave data on disk.

## Category folders

The GUI suggests categories from names. Inspect to search, choose a group and use Only shown, Add shown or Remove shown. File selected table under changes a suggestion. Direct export includes all user tables. To supply private defaults, place a UTF-8 JSON object mapping full table names to supported category labels in Profiles beside the desktop executable. Use the backup filename including its extension followed by .json. Keep that directory private. Profiles apply to backup imports only.

Open Index.html in the export folder to browse the output. Desktop type maps are in Metadata. Oversized Excel tables are retried as CSV and marked in the report. The CLI keeps the flat naming convention. Checksums cover data, type maps, report and any index. The checksum manifest itself requires separate trusted storage.

## Additional testing

Run python tests/categories.py with the CLI executable path to test category exports and oversized values. The SQL fixture harness is for a disposable LocalDB instance only. Synthetic test files should never contain production data.

## Additional import formats

- Use .mysql or .pgsql for UTF-8 files up to 32 MiB consisting exclusively of INSERT INTO statements with explicit column names and literal VALUES tuples. Keep the column order consistent and use unqualified table names. Numbers remain text, including decimal scale. SQL expressions, backslashes, executable comments and conflict clauses are unsupported. This extracts literals without applying database constraints or server-specific type conversion.
- Use .pgcopy for UTF-8 PostgreSQL text blocks beginning with COPY public.orders (id, amount) FROM stdin; followed by tab-separated rows, then a line containing \. Use lowercase unquoted identifiers, \N for NULL and standard backslash escapes for control characters. Binary dumps, full pg_dump scripts and COPY options are unsupported.
- XLSX and XLS input requires plain values and unique text headers on each sheet. Unsupported dates, formulas, errors and empty sheets stop the import. The reader uses the populated cell range and stored values. Formatting, external content, comments, styles and leading/trailing unused cells are outside the data model. Only use trusted workbooks that fit in memory.
- Driver imports compare COUNT(*) with each result count. This can detect some concurrent changes but does not establish snapshot consistency.

## Check an earlier export

Choose the destination parent in the desktop app and select **History & verify**. This lists immediate subfolders containing checksums.json. The CLI equivalent is DataBridge.exe --verify "D:\Exports\store-01". The checker compares the export file set and SHA-256 hashes to the manifest. Keep a trusted copy of the manifest separately. Someone who replaces the manifest and files together can defeat this check.

## Accuracy boundary

The app independently decodes exported cells and compares their types and values to a second scan in the same SQLite transaction, including exact floating point bits. It also compares hashes. For imported sources the Rust check begins with the staged rows. SQL backup imports also compare the staged rows to a second SQL read, using the same formatting for some scalar types. Changed scan order can cause rejection. Checks cover exported SELECT * values, not SQL Server objects, hidden columns or original data types. Compare against independent source counts and known values before relying on an import. No universal accuracy guarantee. Keep originals.

## Command line

For automation in PowerShell, provide an input, a format, and optionally a new destination directory whose parent exists.

~~~powershell
.\DataBridge.exe "D:\Data\store.db" csv "D:\Exports\store-01"
.\DataBridge.exe "D:\Data\archive.zip" xlsx
~~~

Default output goes beside the input with .csv-export or .excel-export appended. Existing folders are refused. Exit code 1 indicates failure. Keep every file in the export together.

## Scope and limits

Use trusted inputs and consistent backups. Close the source application first. A copied SQLite file missing its write-ahead log can silently lack recent commits. Use a standalone SQLite backup for ZIP. Filename extensions do not determine support. A .bac works only if its contents match a supported format.

ZIP supports one file up to 4 GiB uncompressed with stored or deflated data. AES-128, AES-192 and AES-256 were tested using generated archives. No multi-file archives, nested archives or encrypted SQLite databases. Decrypted temporary data and spreadsheet scratch files can reach disk. Normal cleanup is best effort and a crash can leave files behind. Exports are unencrypted.

Each ordinary user table gets its own file. The report maps numbered filenames to source names. Virtual and shadow tables cause rejection. Views, indexes, triggers, implicit row IDs, SQLite internal tables, relationships and full database reconstruction are outside this release.

Excel stores values as text. Excel continues on a new worksheet with repeated headers at one million cells or 64 MiB of encoded field data per sheet. Type maps use one header per table. The limit per cell is 32,767 UTF-16 units. Verification loads a worksheet into memory. Use CSV for larger tables. Import CSV as UTF-8 text with automatic type detection and formula evaluation disabled. Opening or resaving CSV in spreadsheet software may change values.

## Verification and decoding

The engine runs SQLite integrity_check inside a read transaction. For each SELECT * result it hashes the encoded header and rows in order. Each row contributes its ASCII type tags followed by each field's 8-byte little-endian byte length and UTF-8 bytes. It reads back the file and type map, then checks the row count and SHA-256 digest. A failed check prevents publishing the staged folder. This checks export fidelity to the encoder. It cannot prove the source is complete, detect every encoder bug or verify changes made after export.

Each .types line has one tag per column. H means header, T text, N NULL, I signed integer, R SQLite floating point and B blob. Decode only once, using tags first.

- N uses \N. Empty text uses \E.
- B uses \B followed by standard Base64.
- Text or header bytes containing controls or invalid UTF-8 use \X followed by Base64.
- For other text or headers starting with a backslash or potentially formula-like content, remove the single added leading backslash.
- Integer and real fields use Rust decimal rendering of the stored value. Original formatting or precision already lost before storage cannot be recovered.

## Build and tests

Use Rust stable with Windows MSVC build tools. From this source directory run cargo build --release --locked and cargo test --release --locked. Run python smoke.py target\release\databridge.exe with Python 3 for end-to-end fixtures. Dependencies require network access for the first uncached build.

## Desktop build and quality checks

Run build.ps1 in the source directory with the Windows .NET Framework 4.x compiler available. The script builds the worker and emits DataBridge-Desktop.exe in the parent directory. Run the executable with --test and no other arguments to run a hidden GUI preview/export test. Run extended.py with the CLI path for staged imports, archives, selection, SQL restrictions and typed edge cases.

Run python regression.py path/to/databridge.exe --large for literal SQL, PostgreSQL COPY, Excel import, CSV error handling, cancellation, checksum corruption and a 1,000,002-row Excel split test.

## Outstanding work

Qualify SQL restores, DSNs, Access and RAR on representative fixtures before production use. Add independent vendor import reconciliation, proprietary ERP adapters, full vendor dump readers, backup chain handling, restartable jobs and a signed installer. No password cracking is included.
