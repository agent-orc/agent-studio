# Task Detail Git Focus

## Purpose

Code lets a person read and search the code of a card. One panel holds the changed files as a tree with search and areas, and beside it the changes or the whole text of the open file. Delivery holds integration and release status.

![Task detail Git focus](../../../assets/images/detail-git-focus--pinned.png)

## Relevant State

- Manifest id: `task-detail-git-focus`
- Route: `#/tasks/DEMO-9/code`
- Viewport: `1440x900`
- Data state: pinned DEMO-9 task selected from the live board
- Visible state: the switch "Files" and "Commits" with counts, the sum of the lines, the file tree, and the changed source file with the most added lines.
- Further addresses: `#/tasks/DEMO-9/code/files/<path>?line=42` opens a file at a line, `&show=whole` shows the whole file, and `#/tasks/DEMO-9/code/commits` lists the commits.

## How To Recreate The Screenshot

Open the pinned DEMO-9 card, select `task-pane-tab-code`. Wait until `code-lines` shows the lines of the first file. Select a line with a click or Enter to show "Ask about this line". The linked capture records the earlier layout.

## Marketing Usage

Use this image when the website needs to show that Agent Studio makes the
code of a card readable, and that a question can name one line of it.
