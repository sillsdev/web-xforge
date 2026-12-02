import { EnvironmentProviders, inject, provideAppInitializer } from '@angular/core';
import diff from 'fast-diff';
import { isEqual } from 'lodash-es';
import Delta, { AttributeMap, OpIterator } from 'quill-delta';
import { QuillFormatRegistryService } from './quill-format-registry.service';
import { registerScriptureFormats } from './quill-registrations';

/**
 * Provides app initialization registering of custom Quill formats.
 */
export function provideQuillRegistrations(): EnvironmentProviders {
  return provideAppInitializer(() => {
    const formatRegistry = inject(QuillFormatRegistryService);
    registerScriptureFormats(formatRegistry);

    // The Delta diff modified to treat blank ops differently to other ops
    // Modified from: https://github.com/slab/delta/blob/main/src/Delta.ts#L339
    const NULL_CHARACTER = String.fromCharCode(0);
    const SOH_CHARACTER = String.fromCharCode(1);
    Delta.prototype.diff = function newDiff(other: Delta, cursor?: number | diff.CursorInfo): Delta {
      if (this.ops === other.ops) {
        return new Delta();
      }
      const strings = [this, other].map(delta => {
        return delta
          .map(op => {
            if (op.insert != null) {
              // SOH represents blanks, while NULL represents all other ops.
              //
              // Normally, when diff compares a line of ops such as "verse, blank, verse, blank"; it only sees the last
              // op as the new op, and so generates a diff delta that includes all of the preceding ops and blanks.
              // By making blanks look different to other ops in the diff, it will see where in the chain of ops the
              // blanks were inserted, and so only generate a diff that creates the new blank, and not any of the ops
              // that follow it, such as verse numbers.
              if (typeof op.insert === 'string') {
                return op.insert;
              } else if ('blank' in op.insert) {
                return SOH_CHARACTER;
              } else {
                return NULL_CHARACTER;
              }
            }
            const prep = delta === other ? 'on' : 'with';
            throw new Error('diff() called ' + prep + ' non-document');
          })
          .join('');
      });
      const retDelta = new Delta();
      const diffResult = diff(strings[0], strings[1], cursor, true);
      const thisIter = new OpIterator(this.ops);
      const otherIter = new OpIterator(other.ops);
      diffResult.forEach((component: diff.Diff) => {
        let length = component[1].length;
        while (length > 0) {
          let opLength = 0;
          switch (component[0]) {
            case diff.INSERT:
              opLength = Math.min(otherIter.peekLength(), length);
              retDelta.push(otherIter.next(opLength));
              break;
            case diff.DELETE:
              opLength = Math.min(length, thisIter.peekLength());
              thisIter.next(opLength);
              retDelta.delete(opLength);
              break;
            case diff.EQUAL:
              opLength = Math.min(thisIter.peekLength(), otherIter.peekLength(), length);
              const thisOp = thisIter.next(opLength);
              const otherOp = otherIter.next(opLength);
              if (isEqual(thisOp.insert, otherOp.insert)) {
                retDelta.retain(opLength, AttributeMap.diff(thisOp.attributes, otherOp.attributes));
              } else {
                retDelta.push(otherOp).delete(opLength);
              }
              break;
          }
          length -= opLength;
        }
      });
      return retDelta.chop();
    };
  });
}
