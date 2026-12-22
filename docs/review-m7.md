# M7 desktop integration and review

## Using the workspace

The dashboard reads saved profile data. Switching profiles or reopening the application does not run a scan or apply a plan. Catalog rows count all imported references. Completeness uses verified destinations divided by unique required destinations. Status categories can overlap. Check the report timestamp and latest scan scope before acting.

- Ctrl+B toggles the sidebar. Ctrl+D returns to the dashboard. Ctrl+F opens the explorer from the shell and focuses the search box inside it.
- Add folders from **Catalogs and roots** or drop one folder on the shell and choose its role. The scan shortcuts open the task window with the mode selected. Review the scope before starting. Pause, resume and cancel apply to the running scan. Check the job history for checkpoints, errors and skipped files. Throughput includes time paused. The scanner cannot predict the final byte count.
- In **Explorer**, switch between expected destinations and indexed files, expand folders as needed, or browse duplicate signatures. A matching digest and size identify candidates for review. Group membership never authorizes deletion.
- Search by name or path and combine the status, catalog, byte range and chosen-source filters. Save a named filter to reuse it within this profile. Click headers to cycle through ascending, descending and unsorted. Shift-click adds a sort key. Right-click a table for columns and clipboard commands.
- Select individual rows with Ctrl or Shift, or choose **Select page**. Review the counts and snapshot in **Recovery and history**. The all-matching option includes other pages. Physical collection and fills views are for inspection. Use the destination view for corrections and the extras view for quarantine.
- Preview stores a plan in the database. Review skipped entries, conflicts, target paths and backup requirements before confirming. The existing recovery safeguards still apply. No new action edits audio or writes tags. Undo requires inspection of a specific journal entry.

Display settings are shared across the application. The desktop saves normal bounds, maximized state, panes and grid preferences on close. Reader settings and explorer views belong to the active profile. Schema 7 adds preferences after a safety backup for existing v6 databases. Backups may include private searches and folder paths.

## Review findings and checks

- Comparing display labels could confuse different filters with the same label. Recovery now compares filter fields. The selection stores ordered IDs in a connection-local SQLite table. Preview validates the report version, including changes to the chosen source. A replacement report requires a fresh selection.
- Clearing a row had registered extra closing handlers. The window now installs those handlers once. The profile selector restores selection after layout initialization. Column minimum widths, truncation and tooltips help retain readable headers and paths.
- Refreshing history could change the highlighted batch after inspection. Refresh now retains the inspected batch and changing the selection disarms undo. History loading and filtering run in the background.
- Automated checks cover 156 filtered destinations across two pages, cancellation, stale reports and source changes, physical and expected folders, duplicate groups, a locked track, profile isolation, window clamping, both palettes and native WPF controls. Theme tests require 4.5 to 1 contrast for text and semantic colors on the three main surfaces.
- Offscreen checks used a synthetic library and rendered the dashboard and explorer at 100%, 125%, 150% and 200%. Smaller viewports use scrolling. These renders do not exercise live cross-monitor DPI changes.

## Outstanding validation

On Windows 10 and 11, move windows between displays with different scaling, disconnect a monitor and reopen the application. Check keyboard traversal, focus visibility, high contrast transitions and Narrator announcements. Test large all-matching previews before production use. SQLite holds selection IDs, while recovery still materializes the proposed operations and skipped messages in memory. Reports, catalog generation, scheduling and CLI work belong to M8.
