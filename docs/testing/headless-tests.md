# Headless tests

They run the plugin inside AutoCAD 2026, without its window, in AutoCAD's Core Console
(`accoreconsole.exe`) (TST-07, [#67](https://github.com/Ximaz/autocad-mcp/issues/67)). They send
requests to the plugin's real handlers, and check what AutoCAD did: every method, a known drawing's
counts, handles in a saved copy, 100,000 entities, and AutoCAD's UNDO after a request. CI can't run
them: they need a licensed AutoCAD. Run them on the VM before each release, then attach the
results to the release issue: the draft release's checklist asks for its link.

## Run them

1. Download `autocad-mcp-tests.zip` from the CI run of the release's commit: the run's page,
   under **Artifacts**. It has the same plugin as that run's `autocad-mcp.zip`.
2. Copy it to the VM, and extract it.
3. Open a command prompt as administrator in the extracted `autocad-mcp-tests` folder, then run
   `run-tests.cmd`. AutoCAD can stay open.

It runs the tests in English, then in French if AutoCAD has the French language pack, and prints
each test's result. It takes a few minutes. The exit code is 0 only if every test passed.

Core Console only loads .NET code from trusted folders, so `run-tests.cmd` copies the DLLs to
`C:\Program Files\autocad-mcp-tests` for the run, then removes that folder.

## The results

Next to `run-tests.cmd`, for each language:

- `results-<language>.json`: each test's name, result, message and duration, and what the
  handlers logged. Attach these files to the release issue.
- `console-<language>.log`: what Core Console wrote. Look there if a run stopped early.

The tests start in the new drawing that Core Console makes from `acadiso.dwt`, with nothing in
it. A changed `acadiso.dwt` can make the first counts wrong.
