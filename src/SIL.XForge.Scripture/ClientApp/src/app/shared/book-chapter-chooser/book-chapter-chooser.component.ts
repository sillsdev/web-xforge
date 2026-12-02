import { Component, EventEmitter, Input, Output } from '@angular/core';
import { MatOption } from '@angular/material/autocomplete';
import { MatIconButton } from '@angular/material/button';
import { MatFormField } from '@angular/material/form-field';
import { MatIcon } from '@angular/material/icon';
import { MatSelect } from '@angular/material/select';
import { MatTooltip } from '@angular/material/tooltip';
import { TranslocoModule } from '@ngneat/transloco';
import { I18nService } from 'xforge-common/i18n.service';

/**
 * This component is used to choose a book and chapter. Actual navigation on the basis of the selection is the
 * responsibility of the host component.
 */
@Component({
  selector: 'app-book-chapter-chooser',
  templateUrl: './book-chapter-chooser.component.html',
  styleUrls: ['./book-chapter-chooser.component.scss'],
  imports: [TranslocoModule, MatFormField, MatSelect, MatOption, MatIconButton, MatTooltip, MatIcon]
})
export class BookChapterChooserComponent {
  @Input() book?: number;
  @Input() chapters: number[] = [];
  @Input() chapter?: number;
  @Input() prevNextHidden?: boolean = false;
  @Input() bookSelectDisabled: boolean = false;
  @Input() chapterSelectDisabled: boolean = false;

  @Output() chapterChange = new EventEmitter<number>();
  @Output() bookChange = new EventEmitter<number>();

  private _books: number[] = [];

  constructor(readonly i18n: I18nService) {}

  @Input() set books(value: number[]) {
    this._books = Object.values(value).sort((a, b) => a - b);
  }

  get books(): number[] {
    return this._books;
  }

  bookName(book: number): string {
    return this.i18n.localizeBook(book);
  }

  chapterChanged(chapter: number): void {
    this.chapter = chapter;
    this.chapterChange.emit(chapter);
  }

  bookChanged(book: number): void {
    this.book = book;
    this.bookChange.emit(book);
  }

  prevChapter(): void {
    const index = this.chapters.findIndex(c => c === this.chapter);
    this.chapter = this.chapters[index - 1];
    this.chapterChange.emit(this.chapter);
  }

  isPrevChapterDisabled(): boolean {
    const index = this.chapters.findIndex(c => c === this.chapter);
    return this.chapterSelectDisabled || index <= 0;
  }

  nextChapter(): void {
    const index = this.chapters.findIndex(c => c === this.chapter);
    this.chapter = this.chapters[index + 1];
    this.chapterChange.emit(this.chapter);
  }

  isNextChapterDisabled(): boolean {
    const index = this.chapters.findIndex(c => c === this.chapter);
    return this.chapterSelectDisabled || index === this.chapters.length - 1;
  }
}
