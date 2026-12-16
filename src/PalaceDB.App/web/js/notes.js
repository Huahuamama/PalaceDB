// Comments on single cells.
//
// A comment is a note about a value, not part of it: it is stored in the file's side-car
// (`X.cdb.meta.json`) and never travels into the .cdb, so writing one does not mark the
// document unsaved. The grid paints a red corner on a commented cell and puts the text in
// the tooltip; this module owns the dialog and the two context-menu actions behind it.

import { send } from './bridge.js';
import { openModal } from './dialogs.js';
import { grid, state } from './session.js';

/** Long enough for a paragraph of explanation, short enough to stay a tooltip. */
const MAX_LENGTH = 2000;

/** The comment of a cell, or an empty string. */
export function noteOf(row, col) {
  const value = grid.cellValue(row, col);
  return value && typeof value.note === 'string' ? value.note : '';
}

/**
 * Asks for the text of the comment on one cell and stores it. Clearing the box and
 * saving deletes the comment, which is the same thing "Delete Comment" does.
 */
export function promptCellNote(row, col) {
  const column = grid.columns[col];
  if (!state.currentSheet || !column) return;

  const before = noteOf(row, col);
  let input = null;

  openModal({
    title: before ? 'Edit comment' : 'Add comment',
    okLabel: 'Save',
    wide: true,
    build: () => {
      const wrap = document.createElement('div');
      wrap.className = 'form';

      const textRow = document.createElement('label');
      textRow.className = 'form-row form-row-top';

      const caption = document.createElement('span');
      caption.textContent = 'Comment';
      textRow.appendChild(caption);

      input = document.createElement('textarea');
      input.className = 'form-input form-textarea';
      input.rows = 4;
      input.maxLength = MAX_LENGTH;
      input.value = before;
      input.placeholder = 'A note about this cell';
      input.spellcheck = false;
      textRow.appendChild(input);

      wrap.appendChild(textRow);

      const hint = document.createElement('p');
      hint.className = 'form-hint';
      hint.textContent = `Hover the cell to read it. Ctrl+Enter saves, Enter starts a new line. `
        + `Up to ${MAX_LENGTH} characters, kept in the side-car and never written into the .cdb.`;
      wrap.appendChild(hint);

      return wrap;
    },
    onOk: () => {
      send('setCellNote', {
        sheet: state.currentSheet,
        row,
        column: column.name,
        text: input.value,
      });
      return true;
    },
  });
}

/** Removes the comment of one cell. */
export function deleteCellNote(row, col) {
  const column = grid.columns[col];
  if (!state.currentSheet || !column) return;
  send('setCellNote', {
    sheet: state.currentSheet,
    row,
    column: column.name,
    text: '',
  });
}
