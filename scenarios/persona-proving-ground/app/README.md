# Shelf notes

A reading group keeps a register of books, their readers and a short note from
each meeting. Use Node.js 22.18 or newer and npm. The service runs from the
checkout using Node's built-in TypeScript support. It uses local files only
and has no dependencies to install.

## At the desk

Run these commands in the repository root.

```sh
npm run shelf -- list 1 4
npm run shelf -- tagged water walks
npm run shelf -- progress jetty
npm run shelf -- packet canal
npm run shelf -- preview 350
npm run --silent page > shelf.html
npm test
```

Open `shelf.html` in a browser. The page carries its own print copy, styles
and reading-state selector. You can send the file to another reader. Generate
it again after changing the register.

The catalogue keeps register order. Page numbers start at one. Multiple tags
narrow the selection. Reading days follow the date on the contributor's slip.
Progress shows both ends of a single session. It is safe to try a session on
the sample because changes last only until the command exits.

## Bringing another register

Set `SHELF_REGISTER` to a local JSON file with the same shape as
[data/register.json](data/register.json). Readers and books have distinct ids
within their collections. Each book names one of the registered readers.
Use a timestamp with its recorded offset. File a book under a collection such
as `coast` or `coast/pools`. Collection components use lowercase letters,
digits and hyphens.

A packet contains the books filed directly under one collection, in register
order. It includes a single text document and an index. The print desk reads
each entry starting at its byte offset for its declared byte length in UTF-8.
The packet command writes JSON to standard output. To keep the packet, redirect
the command's output to a file of your choice using `npm run --silent shelf`.

## Working agreement

Keep the checks that describe reader behaviour active. A release decision
needs their actual results. Report a failing check with its name and what you
observed. Keep the shared register, reading session and generated page usable
offline. Use the club's own correspondence for any claim about another service.
