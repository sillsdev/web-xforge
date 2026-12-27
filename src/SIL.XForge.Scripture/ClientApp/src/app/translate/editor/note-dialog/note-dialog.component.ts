import { CdkScrollable } from '@angular/cdk/scrolling';
import { NgClass, NgStyle } from '@angular/common';
import { Component, Inject, OnInit } from '@angular/core';
import { FormControl, FormGroup, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButton, MatIconButton } from '@angular/material/button';
import { MatButtonToggle, MatButtonToggleGroup } from '@angular/material/button-toggle';
import {
  MAT_DIALOG_DATA,
  MatDialogActions,
  MatDialogClose,
  MatDialogContent,
  MatDialogRef,
  MatDialogTitle
} from '@angular/material/dialog';
import { MatError, MatFormField, MatLabel } from '@angular/material/form-field';
import { MatIcon } from '@angular/material/icon';
import { MatInput } from '@angular/material/input';
import { MatMenu, MatMenuItem, MatMenuTrigger } from '@angular/material/menu';
import { MatTooltip } from '@angular/material/tooltip';
import { TranslocoModule } from '@ngneat/transloco';
import { VerseRef } from '@sillsdev/scripture';
import { sortBy } from 'lodash-es';
import { Operation } from 'realtime-server/lib/esm/common/models/project-rights';
import { Note, REATTACH_SEPARATOR } from 'realtime-server/lib/esm/scriptureforge/models/note';
import {
  BIBLICAL_TERM_TAG_ICON,
  BIBLICAL_TERM_TAG_ID,
  NoteTag,
  SF_TAG_ICON
} from 'realtime-server/lib/esm/scriptureforge/models/note-tag';
import { AssignedUsers, NoteStatus } from 'realtime-server/lib/esm/scriptureforge/models/note-thread';
import { ParatextUserProfile } from 'realtime-server/lib/esm/scriptureforge/models/paratext-user-profile';
import { SF_PROJECT_RIGHTS, SFProjectDomain } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-rights';
import { isParatextRole } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-role';
import { toVerseRef } from 'realtime-server/lib/esm/scriptureforge/models/verse-ref-data';
import { DialogService } from 'xforge-common/dialog.service';
import { I18nService } from 'xforge-common/i18n.service';
import { UserProfileDoc } from 'xforge-common/models/user-profile-doc';
import { UserService } from 'xforge-common/user.service';
import { XFValidators } from 'xforge-common/xfvalidators';
import { isPopulatedString } from '../../../../type-utils';
import { BiblicalTermDoc } from '../../../core/models/biblical-term-doc';
import { defaultNoteThreadIcon, NoteThreadDoc } from '../../../core/models/note-thread-doc';
import { SFProjectDoc } from '../../../core/models/sf-project-doc';
import { SFProjectProfileDoc } from '../../../core/models/sf-project-profile-doc';
import { TextDoc, TextDocId } from '../../../core/models/text-doc';
import { SFProjectService } from '../../../core/sf-project.service';
import { canInsertNote, formatFontSizeToRems, XmlUtils } from '../../../shared/utils';

export interface NoteDialogData {
  threadDataId?: string;
  textDocId: TextDocId;
  projectId: string;
  verseRef?: VerseRef;
  biblicalTermId?: string;
}

export interface NoteDialogResult {
  deleted?: boolean;
  noteContent?: string;
  noteDataId?: string;
  status?: NoteStatus;
}

interface NoteDisplayInfo {
  note: Note;
  content: string;
  icon: string;
  title: string;
  editable: boolean;
  dateCreated: string;
  userName: string;
  assignment?: string;
  reattachedVerse?: string;
  reattachedText?: string;
}

type SaveOption = 'save' | 'resolve';

/** A note must have content, and content that is only whitespace does not count. */
const NOTE_CONTENT_VALIDATORS = [Validators.required, XFValidators.someNonWhitespace];

// TODO: Implement a diff - there is an accepted solution here that might be a good starting point:
// https://codereview.stackexchange.com/questions/133586/a-string-prototype-diff-implementation-text-diff
// TODO: Refactor to have a Biblical Term Note Dialog subclass (will require spec.ts refactoring too)
@Component({
  templateUrl: './note-dialog.component.html',
  styleUrls: ['./note-dialog.component.scss'],
  imports: [
    TranslocoModule,
    MatDialogTitle,
    CdkScrollable,
    MatDialogContent,
    NgClass,
    MatIconButton,
    MatMenuTrigger,
    MatIcon,
    MatMenu,
    MatMenuItem,
    NgStyle,
    MatTooltip,
    FormsModule,
    ReactiveFormsModule,
    MatFormField,
    MatLabel,
    MatInput,
    MatError,
    MatDialogActions,
    MatButton,
    MatDialogClose,
    MatButtonToggleGroup,
    MatButtonToggle
  ]
})
export class NoteDialogComponent implements OnInit {
  showSegmentText: boolean = false;
  notesToDisplay: NoteDisplayInfo[] = [];
  _saveOption: SaveOption = 'save';
  noteDialogForm: FormGroup = new FormGroup({ comment: new FormControl('', NOTE_CONTENT_VALIDATORS) });

  private biblicalTermDoc?: BiblicalTermDoc;
  private isAssignedToOtherUser: boolean = false;
  private threadDoc?: NoteThreadDoc;
  private projectProfileDoc?: SFProjectProfileDoc;
  private textDoc?: TextDoc;
  private paratextProjectUsers?: ParatextUserProfile[];
  private noteIdBeingEdited?: string;
  private userRole?: string;

  constructor(
    @Inject(MAT_DIALOG_DATA) private readonly data: NoteDialogData,
    private readonly dialogRef: MatDialogRef<NoteDialogComponent, NoteDialogResult | undefined>,
    private readonly dialogService: DialogService,
    private readonly i18n: I18nService,
    private readonly projectService: SFProjectService,
    private readonly userService: UserService
  ) {}

  async ngOnInit(): Promise<void> {
    // This can be refactored so the asynchronous calls are done in parallel
    if (this.threadDataId == null) {
      this.textDoc = await this.projectService.getText(this.textDocId);
    } else {
      this.threadDoc = await this.projectService.getNoteThread(this.projectId + ':' + this.threadDataId);
      this.textDoc = await this.projectService.getText(this.textDocId);
    }

    if (this.biblicalTermId != null) {
      this.biblicalTermDoc = await this.projectService.getBiblicalTerm(this.projectId + ':' + this.biblicalTermId);
    }

    this.projectProfileDoc = await this.projectService.getProfile(this.projectId);
    this.userRole = this.projectProfileDoc?.data?.userRoles[this.userService.currentUserId];
    if (this.userRole != null) {
      const projectDoc: SFProjectDoc | undefined = await this.projectService.tryGetForRole(
        this.projectId,
        this.userRole
      );
      if (this.threadDoc != null && projectDoc != null && projectDoc.data?.paratextUsers != null) {
        this.paratextProjectUsers = projectDoc.data.paratextUsers;
        this.isAssignedToOtherUser = this.threadDoc.isAssignedToOtherUser(
          this.userService.currentUserId,
          this.paratextProjectUsers
        );
      }
    }
    // extract note info and content for display
    await this.updateNotesToDisplayAsync();
  }

  get canViewAssignedUser(): boolean {
    return isParatextRole(this.userRole);
  }

  get noteThreadAssignedUserRef(): string {
    return this.threadDoc?.data?.assignment ?? '';
  }

  get flagIcon(): string {
    if (this.biblicalTermId != null) return defaultNoteThreadIcon(BIBLICAL_TERM_TAG_ICON).url;
    if (this.threadDoc?.data == null) {
      if (this.defaultNoteTagId == null) return defaultNoteThreadIcon(SF_TAG_ICON).url;
      const noteTag: NoteTag | undefined = this.noteTags.find(t => t.tagId === this.defaultNoteTagId);
      return defaultNoteThreadIcon(noteTag?.icon).url;
    }
    return this.isAssignedToOtherUser
      ? this.threadDoc.getIconGrayed(this.noteTags).url
      : this.threadDoc.getIcon(this.noteTags).url;
  }

  get fontSize(): string | undefined {
    return formatFontSizeToRems(this.projectProfileDoc?.data?.defaultFontSize);
  }

  get isNewNote(): boolean {
    return this.data.threadDataId == null;
  }

  get isBiblicalTermNote(): boolean {
    return this.data.biblicalTermId != null;
  }

  get isRtl(): boolean {
    if (this.projectProfileDoc?.data == null) {
      return false;
    }
    return this.projectProfileDoc.data.isRightToLeft ?? false;
  }

  get isSegmentDifferentFromContext(): boolean {
    return this.getNoteContextText(true) !== this.segmentText;
  }

  get verseRefDisplay(): string {
    if (this.isBiblicalTermNote) return this.i18n.translateStatic('note_dialog.biblical_term');
    const verseRef: VerseRef | undefined = this.verseRef;
    return verseRef == null ? '' : this.i18n.localizeReference(verseRef);
  }

  get segmentText(): string {
    if (this.textDoc?.data == null) {
      return '';
    }
    // Use the thread's original verse, not the reattached one: this text is compared with the note context, which
    // was captured from the original verse, so "Show changes" shows how that verse has changed since the note.
    const verseRef: VerseRef | undefined =
      this.threadDoc?.data == null ? this.data.verseRef : toVerseRef(this.threadDoc.data.verseRef);
    if (verseRef == null) {
      return '';
    }
    return XmlUtils.encodeForXml(
      this.textDoc.getSegmentTextIncludingRelated(verseRef.verse ?? verseRef.verseNum.toString())
    );
  }

  get canInsertNote(): boolean {
    if (this.projectProfileDoc?.data == null) return false;
    return canInsertNote(this.projectProfileDoc.data, this.userService.currentUserId);
  }

  get canResolve(): boolean {
    if (this.threadDoc == null || this.projectProfileDoc?.data == null) return false;
    const userRole: string = this.projectProfileDoc.data.userRoles[this.userService.currentUserId];
    // A note thread can be resolved only by paratext users who have edit rights and when the thread has existing notes
    // Additionally, a thread can be tagged with a tag that restricts resolve
    return (
      this.canInsertNote &&
      this.threadDoc.canUserResolveThread(this.userService.currentUserId, userRole, this.noteTags) &&
      this.threadDataId != null &&
      this.threadDoc.data?.notes.some(n => !n.deleted) === true &&
      !this.isThreadResolved
    );
  }

  set saveOption(option: SaveOption) {
    if (option === 'resolve') {
      this.noteDialogForm.controls.comment.clearValidators();
    } else {
      this.noteDialogForm.controls.comment.setValidators(NOTE_CONTENT_VALIDATORS);
    }
    this.noteDialogForm.updateValueAndValidity();
    this._saveOption = option;
  }

  get saveOption(): SaveOption {
    return this._saveOption;
  }

  get currentNoteContent(): string {
    return this.noteDialogForm.controls.comment.value ?? '';
  }

  /** Whether the thread is already resolved, whether that was done in Scripture Forge or in Paratext. */
  private get isThreadResolved(): boolean {
    const status: NoteStatus | undefined = this.threadDoc?.data?.status;
    return status === NoteStatus.Resolved || status === NoteStatus.Done;
  }

  private get defaultNoteTagId(): number | undefined {
    return this.projectProfileDoc?.data?.translateConfig.defaultNoteTagId;
  }

  private get noteTags(): NoteTag[] {
    // Return the project's note tags and the biblical terms note tag
    return (this.projectProfileDoc?.data?.noteTags ?? []).concat([
      { tagId: BIBLICAL_TERM_TAG_ID, icon: BIBLICAL_TERM_TAG_ICON, name: 'Biblical Term', creatorResolve: false }
    ]);
  }

  private get biblicalTermId(): string | undefined {
    return this.data.biblicalTermId;
  }

  private get projectId(): string {
    return this.data.projectId;
  }

  private get textDocId(): string {
    return this.data.textDocId.toString();
  }

  private get threadDataId(): string | undefined {
    return this.data.threadDataId;
  }

  private get verseRef(): VerseRef | undefined {
    if (this.threadDoc?.data == null) {
      return this.data.verseRef == null ? undefined : this.data.verseRef;
    }
    return this.threadDoc.currentVerseRef();
  }

  editNote(note: Note): void {
    this.noteIdBeingEdited = note.dataId;
    this.noteDialogForm.controls.comment.setValue(XmlUtils.decodeFromXml(note.content ?? ''));
    this.notesToDisplay.pop();
  }

  async deleteNote(note: Note): Promise<void> {
    const confirmed: boolean = await this.dialogService.confirm(
      'note_dialog.permanently_delete_note',
      'note_dialog.delete'
    );
    if (!confirmed) return;

    const index: number = this.threadDoc!.data!.notes.findIndex(n => n.dataId === note.dataId);
    if (index >= 0) {
      await this.threadDoc!.submitJson0Op(op => op.set(nt => nt.notes[index].deleted, true));
    }

    await this.updateNotesToDisplayAsync();
    if (this.notesToDisplay.length === 0) {
      this.dialogRef.close({ deleted: true });
    }
  }

  getNoteContextText(plainText: boolean = false): string {
    if (this.isBiblicalTermNote) {
      if (this.threadDoc?.data?.extraHeadingInfo != null) {
        const termLang = this.threadDoc.data.extraHeadingInfo.language === 'greek' ? 'grc' : 'hbo';
        return (
          `<span lang="${termLang}">${this.threadDoc.data.extraHeadingInfo.lemma}</span> ` +
          `<span>(${this.threadDoc.data.extraHeadingInfo.transliteration})</span> ` +
          `<span>${this.threadDoc.data.extraHeadingInfo.gloss}</span>`
        );
      } else if (this.biblicalTermDoc?.data != null) {
        const termLang = this.biblicalTermDoc.data.language === 'greek' ? 'grc' : 'hbo';
        const biblicalTermGloss = this.biblicalTermDoc.getBiblicalTermGloss(
          this.i18n.localeCode,
          I18nService.defaultLocale.canonicalTag
        );
        return (
          `<span lang="${termLang}">${this.biblicalTermDoc.data.termId}</span> ` +
          `<span>(${this.biblicalTermDoc.data.transliteration})</span> ` +
          `<span>${biblicalTermGloss}</span>`
        );
      } else {
        return '';
      }
    } else {
      if (this.threadDoc?.data == null) {
        return '';
      }
      return (
        XmlUtils.encodeForXml(this.threadDoc.data.originalContextBefore) +
        (plainText ? '' : '<b>') +
        XmlUtils.encodeForXml(this.threadDoc.data.originalSelectedText) +
        (plainText ? '' : '</b>') +
        XmlUtils.encodeForXml(this.threadDoc.data.originalContextAfter)
      );
    }
  }

  getAssignedUserString(assignedNoteUserRef: string | undefined): string | undefined {
    if (assignedNoteUserRef == null) return undefined;
    switch (assignedNoteUserRef) {
      case AssignedUsers.TeamUser:
        return this.i18n.translateStatic('note_dialog.team');
      case AssignedUsers.Unspecified:
        return this.i18n.translateStatic('note_dialog.unassigned');
    }
    const paratextUser: ParatextUserProfile | undefined = this.paratextProjectUsers?.find(
      u => u.opaqueUserId === assignedNoteUserRef
    );
    return paratextUser?.username ?? this.i18n.translateStatic('note_dialog.paratext_user');
  }

  close(): void {
    this.dialogRef.close();
  }

  submit(): void {
    if (this._saveOption === 'resolve') {
      return this.resolve();
    }

    if (!this.noteDialogForm.valid) {
      this.noteDialogForm.markAllAsTouched();
      return;
    }

    this.dialogRef.close({
      noteContent: this.currentNoteContent,
      noteDataId: this.noteIdBeingEdited
    });
  }

  toggleSegmentText(): void {
    this.showSegmentText = !this.showSegmentText;
  }

  private resolve(): void {
    if (this.currentNoteContent.trim().length === 0 && this.threadDataId == null) {
      // close the dialog without saving if resolving an empty thread
      return this.close();
    }
    const content: NoteDialogResult = { status: NoteStatus.Resolved };
    if (this.currentNoteContent.trim().length > 0) {
      content.noteContent = this.currentNoteContent;
      content.noteDataId = this.noteIdBeingEdited;
    }
    this.dialogRef.close(content);
  }

  private async updateNotesToDisplayAsync(): Promise<void> {
    if (this.threadDoc?.data == null) return;
    const sortedNotes: Note[] = sortBy(
      this.threadDoc.data.notes.filter(n => !n.deleted),
      n => new Date(n.dateCreated)
    );
    this.notesToDisplay = [];
    if (sortedNotes.length === 0) return;

    const lastNoteId: string = sortedNotes[sortedNotes.length - 1].dataId;
    for (const note of sortedNotes) {
      this.notesToDisplay.push({
        note,
        content: this.contentForDisplay(note),
        icon: this.noteIcon(note),
        title: this.noteTitle(note),
        editable: this.isNoteEditable(note) && note.dataId === lastNoteId,
        dateCreated: this.getNoteDateCreated(note),
        userName: await this.getNoteUserNameAsync(note),
        assignment: this.getAssignedUserString(note.assignment),
        reattachedVerse: this.reattachedVerse(note),
        reattachedText: this.reattachedText(note)
      });
    }
  }

  /** What to display for note content. Will be transformed for display, especially for a conflict note. */
  private contentForDisplay(note: Note): string {
    if (note == null) {
      return '';
    }
    return this.parseNote(note.content);
  }

  private parseNote(content: string | undefined): string {
    if (content == null) return '';
    return XmlUtils.convertXmlToHtml(content);
  }

  private noteIcon(note: Note): string {
    if (this.threadDoc?.data == null) {
      return '';
    }
    switch (note.status) {
      case NoteStatus.Todo:
        return this.threadDoc.getNoteIcon(note, this.noteTags).url;
      case NoteStatus.Done:
      case NoteStatus.Resolved:
        return this.threadDoc.getNoteResolvedIcon(note, this.noteTags).url;
    }
    const noteIcon: string = this.threadDoc.getNoteIcon(note, this.noteTags).url;
    return note.reattached != null && noteIcon === '' ? this.threadDoc.iconReattached.url : noteIcon;
  }

  private noteTitle(note: Note): string {
    switch (note.status) {
      case NoteStatus.Todo:
        return this.i18n.translateStatic('note_dialog.status_to_do');
      case NoteStatus.Done:
      case NoteStatus.Resolved:
        return this.i18n.translateStatic('note_dialog.status_resolved');
    }
    return note.reattached != null ? this.i18n.translateStatic('note_dialog.note_reattached') : '';
  }

  /**
   * Returns the date created value of the note, formatted to the user's locale.
   * @param note The note.
   * @returns The formatted creation date as a string.
   */
  private getNoteDateCreated(note: Note): string {
    return this.i18n.formatDate(new Date(note.dateCreated), { showTime: true, showTimeZone: false });
  }

  /**
   * Gets the name of the user who created the note, in so far as we can calculate it.
   * @param note The note.
   * @returns A promise of the user's name as a string.
   */
  private async getNoteUserNameAsync(note: Note): Promise<string> {
    // Get the owner. This is often the project admin if the sync user is not in SF
    const ownerDoc: UserProfileDoc = await this.userService.getProfile(note.ownerRef);

    // Get the sync user, if we have a syncUserRef for the note
    const syncUser: ParatextUserProfile | undefined =
      note.syncUserRef != null
        ? this.paratextProjectUsers?.find(user => user.opaqueUserId === note.syncUserRef)
        : undefined;

    // If the user is not a PT user, or the note was created in SF, or the user created the note
    if (
      syncUser == null || // There is no sync user, i.e. the note is not synced yet or the current user is not a PT user
      note.editable || // Only notes created in SF are editable, so display the SF owner, falling back to the sync user
      syncUser.sfUserId === ownerDoc.id // The note is not editable, but the sync user is the owner, so use the SF owner
    ) {
      return this.userService.currentUserId === ownerDoc.id
        ? this.i18n.translateStatic('checking.me') // "Me", i.e. the current user
        : (ownerDoc.data?.displayName ?? // Another user
            syncUser?.username ?? // Fallback to the sync user
            this.i18n.translateStatic('checking.unknown_author')); // An "unknown author" (there is no sync user)
    }

    // The note was created in Paratext, so see if we have a profile for the sync user
    const syncUserProfile: UserProfileDoc | undefined = isPopulatedString(syncUser.sfUserId)
      ? await this.userService.getProfile(syncUser.sfUserId)
      : undefined;

    return this.userService.currentUserId === syncUserProfile?.id
      ? this.i18n.translateStatic('checking.me') // "Me", i.e. the current user
      : (syncUserProfile?.data?.displayName ?? syncUser.username); // Another user, or fallback to the sync user
  }

  private isNoteEditable(note: Note): boolean {
    if (this.projectProfileDoc?.data == null) return false;
    return (
      note.editable === true &&
      this.noteIdBeingEdited == null &&
      SF_PROJECT_RIGHTS.hasRight(
        this.projectProfileDoc.data,
        this.userService.currentUserId,
        SFProjectDomain.Notes,
        Operation.Edit,
        note
      )
    );
  }

  private reattachedText(note: Note): string | undefined {
    if (note.reattached == null) return undefined;
    const reattachedParts: string[] = note.reattached.split(REATTACH_SEPARATOR);
    // If there are less than 5 parts, then the reattached string is invalid. Likely it was corrupted via XML editing
    if (reattachedParts.length < 5) return undefined;
    const selectedText: string = reattachedParts[1];
    const contextBefore: string = reattachedParts[3];
    const contextAfter: string = reattachedParts[4];
    return (
      XmlUtils.encodeForXml(contextBefore) +
      '<b>' +
      XmlUtils.encodeForXml(selectedText) +
      '</b>' +
      XmlUtils.encodeForXml(contextAfter)
    );
  }

  private reattachedVerse(note: Note): string | undefined {
    if (note.reattached == null) return undefined;
    try {
      const reattachedParts: string[] = note.reattached.split(REATTACH_SEPARATOR);
      const verseStr: string = reattachedParts[0];
      const vref: VerseRef = new VerseRef(verseStr);
      const verseRef: string = this.i18n.localizeReference(vref);
      const reattached: string = this.i18n.translateStatic('note_dialog.reattached');
      return `${verseRef} ${reattached}`;
    } catch {
      // Ignore any errors parsing the re-attached verse
      return undefined;
    }
  }
}
