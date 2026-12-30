import { provideHttpClient, withInterceptorsFromDi } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { DebugElement } from '@angular/core';
import { ComponentFixture, fakeAsync, flush, TestBed } from '@angular/core/testing';
import { MatDialog, MatDialogConfig, MatDialogRef } from '@angular/material/dialog';
import { By } from '@angular/platform-browser';
import { Canon, VerseRef } from '@sillsdev/scripture';
import { TextInfo } from 'realtime-server/lib/esm/scriptureforge/models/text-info';
import { ChildViewContainerComponent, configureTestingModule, getTestTranslocoModule } from 'xforge-common/test-utils';
import { TextsByBookId } from '../core/models/texts-by-book-id';
import { ScriptureChooserDialogComponent, ScriptureChooserDialogData } from './scripture-chooser-dialog.component';

describe('ScriptureChooserDialog', () => {
  configureTestingModule(() => ({
    imports: [getTestTranslocoModule(), ScriptureChooserDialogComponent],
    providers: [provideHttpClient(withInterceptorsFromDi()), provideHttpClientTesting()]
  }));

  let env: TestEnvironment;
  afterEach(fakeAsync(() => {
    while (env.backoutButton != null) {
      env.click(env.backoutButton);
    }
  }));

  it('initially shows book chooser, close button', () => {
    env = new TestEnvironment();
    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).toContain('book');
    expect(env.dialogText).toContain('Matthew');
  });

  it('clicking book goes to chapter chooser, shows back button', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookEphesians);
    expect(env.reference.trim()).toEqual('Ephesians');
    expect(env.dialogText).not.toContain(env.closeIconName);
    expect(env.dialogText).not.toContain('book');
    expect(env.dialogText).not.toContain('Matthew');
    expect(env.dialogText).toContain(env.backIconName);
    expect(env.dialogText).toContain('chapter');
    expect(env.chapter3).withContext('missing chapter 3 button').not.toBeNull();
  }));

  it('clicking chapter goes to verse chooser, shows back button', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookEphesians);
    env.click(env.chapter3);
    expect(env.reference).toEqual('Ephesians 3');
    expect(env.dialogText).not.toContain(env.closeIconName);
    expect(env.dialogText).not.toContain('book');
    expect(env.dialogText).not.toContain('Matthew');
    expect(env.dialogText).not.toContain('chapter');
    expect(env.dialogText).toContain(env.backIconName);
    expect(env.verse21).withContext('missing verse 21 button').not.toBeNull();
  }));

  it('clicking verse closes and reports selection', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookEphesians);
    env.click(env.chapter3);
    env.click(env.verse21);
    expect(env.dialogResult!.toString()).toEqual('EPH 3:21');
  }));

  it('clicking X closes. dialog reports cancelled.', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.backoutButton);
    expect(env.dialogResult).toEqual('close');
  }));

  it('clicking back at chapter selection goes to book selection', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookEphesians);
    env.click(env.backoutButton);
    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).toContain('book');
    expect(env.dialogText).toContain('Matthew');
  }));

  it('clicking back at verse selection goes to chapter selection', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookEphesians);
    env.click(env.chapter3);
    env.click(env.backoutButton);
    expect(env.dialogText).toContain(env.backIconName);
    expect(env.dialogText).toContain('chapter');
    expect(env.chapter3).withContext('missing chapter 3 button').not.toBeNull();
  }));

  it('book not highlighted, if no (undefined) incoming reference', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: undefined });
    flush();
    expect(env.highlightedButton).toBeNull();
  }));

  it('book not highlighted, if no (omitted) incoming reference', fakeAsync(() => {
    env = new TestEnvironment();
    flush();
    expect(env.highlightedButton).toBeNull();
  }));

  it('book highlighted', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('ROM', '11', '33') });
    flush();
    env.fixture.detectChanges();
    expect(env.highlightedButton).not.toBeNull();
  }));

  it('chapter not highlighted, if no incoming reference', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookRomans);
    expect(env.highlightedButton).toBeNull();
  }));

  it('chapter highlighted, if showing incoming book reference', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('ROM', '11', '33') });
    env.click(env.bookRomans);
    expect(env.highlightedButton).not.toBeNull();
  }));

  it('chapter not highlighted if not in right book', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('ROM', '11', '33') });
    env.click(env.bookEphesians);
    expect(env.highlightedButton).toBeNull();
  }));

  it('verse not highlighted, if no incoming reference', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookRomans);
    env.click(env.chapter11);
    expect(env.highlightedButton).toBeNull();
  }));

  it('verse highlighted, if showing incoming book and chapter reference', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('ROM', '11', '33') });
    env.click(env.bookRomans);
    env.click(env.chapter11);
    expect(env.highlightedButton).not.toBeNull();
  }));

  it('verse not highlighted if in right book but wrong chapter', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('ROM', '11', '33') });
    env.click(env.bookRomans);
    env.click(env.chapter3);
    expect(env.highlightedButton).toBeNull();
  }));

  it('verse not highlighted if in right chapter number but wrong book', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('ROM', '3', '1') });
    env.click(env.bookEphesians);
    env.click(env.chapter3);
    expect(env.highlightedButton).toBeNull();
  }));

  it('input is received', fakeAsync(() => {
    env = new TestEnvironment({ inputScriptureReference: new VerseRef('EPH', '3', '21') });
    flush();
    expect(env.component.data.input!.book).toEqual('EPH');
    expect(env.component.data.input!.chapter).toEqual('3');
    expect(env.component.data.input!.verse).toEqual('21');
  }));

  it('only shows books that we seed (from project)', fakeAsync(() => {
    env = new TestEnvironment();
    flush();
    expect(env.dialogText).toContain('Exodus');
    expect(env.dialogText).toContain('Matthew');
    expect(env.dialogText).not.toContain('Genesis');
    expect(env.dialogText).not.toContain('Acts');
  }));

  it('only shows chapters that we seed (from project)', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookRomans);
    expect(env.dialogText).toContain('11');
    expect(env.dialogText).toContain('12');
    expect(env.dialogText).not.toContain('10');
  }));

  it('shows correct number of verses for a given book and chapter', fakeAsync(() => {
    env = new TestEnvironment();
    env.click(env.bookRomans);
    env.click(env.chapter11);
    expect(env.dialogText).toContain('1');
    expect(env.dialogText).toContain('2');
    expect(env.dialogText).toContain('3');
    expect(env.dialogText).toContain('34');
    expect(env.dialogText).toContain('35');
    const lastVerseOfRomans11 = '36';
    expect(env.dialogText).toContain(lastVerseOfRomans11);
    const nonexistentVerseOfRomans11 = '37';
    expect(env.dialogText).not.toContain(nonexistentVerseOfRomans11);
  }));

  it('splits input books by OT and NT', () => {
    env = new TestEnvironment();
    expect(env.component.otBooks.includes('EXO')).toBe(true);
    expect(env.component.ntBooks.includes('EXO')).toBe(false);
    expect(env.component.ntBooks.includes('MAT')).toBe(true);
    expect(env.component.ntBooks.includes('ROM')).toBe(true);
    expect(env.component.otBooks.includes('MAT')).toBe(false);
    expect(env.component.otBooks.includes('ROM')).toBe(false);
  });

  it('knows if project has any OT books', () => {
    env = new TestEnvironment();
    expect(env.component.hasOTBooks).toBe(true);
  });

  it("knows if project doesn't have any OT books", () => {
    const onlyNTTexts: TextInfo[] = [
      {
        bookNum: 49,
        chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
        hasSource: false,
        permissions: {}
      },
      {
        bookNum: 45,
        chapters: [
          { number: 3, lastVerse: 31, isValid: true, permissions: {} },
          { number: 11, lastVerse: 36, isValid: true, permissions: {} },
          { number: 12, lastVerse: 21, isValid: true, permissions: {} }
        ],
        hasSource: false,
        permissions: {}
      }
    ];
    env = new TestEnvironment({ textsInProject: onlyNTTexts });
    expect(env.component.hasOTBooks).toBe(false);
  });

  it('only shows verses if providing end-selection', fakeAsync(() => {
    env = new TestEnvironment({
      inputScriptureReference: new VerseRef('EPH', '3', '17'),
      rangeStart: new VerseRef('EPH', '3', '15')
    });
    expect(env.reference).toContain('Ephesians 3');
    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).not.toContain(env.backIconName);
    // Should contain verses from starting verse to last verse, inclusive.
    expect(env.dialogText).not.toContain('13');
    expect(env.dialogText).not.toContain('14');
    expect(env.dialogText).toContain('15');
    expect(env.dialogText).toContain('16');
    expect(env.dialogText).toContain('21');

    env.click(env.verse21);
    expect(env.dialogResult!.toString()).toEqual('EPH 3:21');
  }));

  it('shows chapter chooser first if project has only one book', fakeAsync(() => {
    const texts: TextInfo[] = [
      {
        bookNum: 49,
        chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
        hasSource: false,
        permissions: {}
      }
    ];
    env = new TestEnvironment({ textsInProject: texts });
    expect(env.component.showing).toEqual('chapters');
    expect(env.reference).toEqual('Ephesians');
  }));

  it('only shows verses if providing end-selection, even when project has only one book', fakeAsync(() => {
    const texts: TextInfo[] = [
      {
        bookNum: 49,
        chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
        hasSource: false,
        permissions: {}
      }
    ];
    env = new TestEnvironment({ textsInProject: texts, rangeStart: new VerseRef('EPH', '3', '15') });
    expect(env.component.showing).toEqual('rangeEnd');
    expect(env.reference).toEqual('Ephesians 3');
    expect(env.dialogText).toContain('Choose end verse');
    expect(env.dialogText).not.toContain(env.backIconName);
    expect(env.dialogText).not.toContain('14');
    expect(env.dialogText).toContain('15');

    env.click(env.verse21);
    expect(env.dialogResult!.toString()).toEqual('EPH 3:21');
  }));

  it('close button works for end-selection chooser', fakeAsync(() => {
    env = new TestEnvironment({
      rangeStart: new VerseRef('EPH', '3', '15')
    });
    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.reference).toContain('Ephesians 3');
    env.click(env.backoutButton);
    expect(env.dialogResult).toEqual('close');
  }));

  it('only shows verses if providing end-selection when project has only one book', fakeAsync(() => {
    const texts: TextInfo[] = [
      {
        bookNum: 8,
        chapters: [
          { number: 1, lastVerse: 22, isValid: true, permissions: {} },
          { number: 2, lastVerse: 23, isValid: true, permissions: {} }
        ],
        hasSource: false,
        permissions: {}
      }
    ];
    env = new TestEnvironment({ textsInProject: texts, rangeStart: new VerseRef('RUT', '1', '20') });

    expect(env.component.showing).toEqual('rangeEnd');
    expect(env.reference).toContain('Ruth 1');
    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).not.toContain(env.backIconName);
    expect(env.buttonWithText('19')).toBeUndefined();
    expect(env.buttonWithText('23')).toBeUndefined();

    env.click(env.buttonWithText('22'));
    expect(env.dialogResult!.toString()).toEqual('RUT 1:22');
  }));

  it('ignores rangeStart if book not in texts', fakeAsync(() => {
    const texts: TextInfo[] = [
      {
        bookNum: 49,
        chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
        hasSource: false,
        permissions: {}
      },
      {
        bookNum: 45,
        chapters: [
          { number: 3, lastVerse: 31, isValid: true, permissions: {} },
          { number: 11, lastVerse: 36, isValid: true, permissions: {} },
          { number: 12, lastVerse: 21, isValid: true, permissions: {} }
        ],
        hasSource: false,
        permissions: {}
      }
      // No RUT text
    ];

    env = new TestEnvironment({
      inputScriptureReference: new VerseRef('EPH', '3', '17'),
      textsInProject: texts,
      // rangeStart is for book that is not in texts
      rangeStart: new VerseRef('RUT', '3', '15')
    });
    flush();

    // Is not 'rangeEnd'
    expect(env.component.showing).toEqual('books');

    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).toContain('book');
    // Other books are shown to select from other than inputScriptureReference and rangeStart books.
    expect(env.dialogText).toContain('Romans');

    // Should not contain a Scripture reference
    expect(env.dialogText).not.toContain('Ephesians 3:17');
    expect(env.dialogText).not.toContain('Ruth 3:15');

    // Did not pre-select rangeStart values.
    expect(env.component.selection.book).toBeUndefined();
    expect(env.component.selection.chapter).toBeUndefined();
  }));

  it('ignores rangeStart if chapter not in texts', fakeAsync(() => {
    const texts: TextInfo[] = [
      {
        bookNum: 49,
        chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
        hasSource: false,
        permissions: {}
      },
      {
        bookNum: 45,
        chapters: [
          { number: 3, lastVerse: 31, isValid: true, permissions: {} },
          { number: 11, lastVerse: 36, isValid: true, permissions: {} },
          { number: 12, lastVerse: 21, isValid: true, permissions: {} }
        ],
        hasSource: false,
        permissions: {}
      }
    ];

    env = new TestEnvironment({
      inputScriptureReference: new VerseRef('EPH', '3', '17'),
      textsInProject: texts,
      // rangeStart is for chapter that is not in texts
      rangeStart: new VerseRef('ROM', '4', '15')
    });
    flush();

    // Is not 'rangeEnd'
    expect(env.component.showing).toEqual('books');

    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).toContain('book');
    expect(env.dialogText).toContain('Romans');
    expect(env.dialogText).toContain('Ephesians');

    // Should not contain a Scripture reference
    expect(env.dialogText).not.toContain('Ephesians 3:17');
    expect(env.dialogText).not.toContain('Romans 4:15');

    // Did not pre-select rangeStart values.
    expect(env.component.selection.book).toBeUndefined();
    expect(env.component.selection.chapter).toBeUndefined();
  }));

  it('ignores rangeStart if verse > lastVerse', fakeAsync(() => {
    const texts: TextInfo[] = [
      {
        bookNum: 49,
        chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
        hasSource: false,
        permissions: {}
      },
      {
        bookNum: 45,
        chapters: [
          { number: 3, lastVerse: 31, isValid: true, permissions: {} },
          { number: 11, lastVerse: 36, isValid: true, permissions: {} },
          { number: 12, lastVerse: 21, isValid: true, permissions: {} }
        ],
        hasSource: false,
        permissions: {}
      }
    ];

    env = new TestEnvironment({
      inputScriptureReference: new VerseRef('EPH', '3', '17'),
      textsInProject: texts,
      // rangeStart is for invalid verse
      rangeStart: new VerseRef('ROM', '3', '99')
    });
    flush();

    // Is not 'rangeEnd'
    expect(env.component.showing).toEqual('books');

    expect(env.dialogText).toContain(env.closeIconName);
    expect(env.dialogText).toContain('book');
    expect(env.dialogText).toContain('Romans');
    expect(env.dialogText).toContain('Ephesians');

    // Should not contain a Scripture reference
    expect(env.dialogText).not.toContain('Ephesians 3:17');
    expect(env.dialogText).not.toContain('Romans 3:99');

    // Did not pre-select rangeStart values.
    expect(env.component.selection.book).toBeUndefined();
    expect(env.component.selection.chapter).toBeUndefined();
  }));

  class TestEnvironment {
    fixture: ComponentFixture<ChildViewContainerComponent>;
    component: ScriptureChooserDialogComponent;
    dialogRef: MatDialogRef<ScriptureChooserDialogComponent>;
    dialogResult?: 'close' | VerseRef;
    closeIconName = 'close';
    backIconName = 'navigate_before';

    constructor(args?: { inputScriptureReference?: VerseRef; textsInProject?: TextInfo[]; rangeStart?: VerseRef }) {
      this.fixture = TestBed.createComponent(ChildViewContainerComponent);
      const viewContainerRef = this.fixture.componentInstance.childViewContainer;

      let inputScriptureReference;
      let rangeStart;
      if (args) {
        inputScriptureReference = args.inputScriptureReference;
        rangeStart = args.rangeStart;
      }

      let textsInProject: TextInfo[] = [
        {
          bookNum: 2,
          chapters: [
            { number: 39, lastVerse: 43, isValid: true, permissions: {} },
            { number: 40, lastVerse: 38, isValid: true, permissions: {} }
          ],
          hasSource: false,
          permissions: {}
        },
        {
          bookNum: 40,
          chapters: [
            { number: 1, lastVerse: 25, isValid: true, permissions: {} },
            { number: 2, lastVerse: 23, isValid: true, permissions: {} }
          ],
          hasSource: false,
          permissions: {}
        },
        {
          bookNum: 49,
          chapters: [{ number: 3, lastVerse: 21, isValid: true, permissions: {} }],
          hasSource: false,
          permissions: {}
        },
        {
          bookNum: 45,
          chapters: [
            { number: 3, lastVerse: 31, isValid: true, permissions: {} },
            { number: 11, lastVerse: 36, isValid: true, permissions: {} },
            { number: 12, lastVerse: 21, isValid: true, permissions: {} }
          ],
          hasSource: false,
          permissions: {}
        }
      ];
      if (args && args.textsInProject) {
        textsInProject = args.textsInProject;
      }

      const booksAndChaptersToShow: TextsByBookId = {};
      textsInProject.forEach(text => (booksAndChaptersToShow[Canon.bookNumberToId(text.bookNum)] = text));

      const config: MatDialogConfig<ScriptureChooserDialogData> = {
        viewContainerRef: viewContainerRef,
        data: { input: inputScriptureReference, booksAndChaptersToShow: booksAndChaptersToShow, rangeStart: rangeStart }
      };
      this.dialogRef = TestBed.inject(MatDialog).open(ScriptureChooserDialogComponent, config);
      this.dialogRef.afterClosed().subscribe(result => (this.dialogResult = result));
      this.component = this.dialogRef.componentInstance;

      this.fixture.detectChanges();
    }

    get overlayContainerElement(): HTMLElement {
      return this.fixture.nativeElement.parentElement.querySelector('.cdk-overlay-container');
    }

    get dialogText(): string | null {
      return this.overlayContainerElement.textContent;
    }

    get bookEphesians(): DebugElement {
      return this.buttonWithText('Ephesians');
    }

    get bookRomans(): DebugElement {
      return this.buttonWithText('Romans');
    }

    get chapter3(): DebugElement {
      return this.buttonWithText('3');
    }

    get chapter11(): DebugElement {
      return this.buttonWithText('11');
    }

    get verse21(): DebugElement {
      return this.buttonWithText('21');
    }

    get verse33(): DebugElement {
      return this.buttonWithText('33');
    }

    get reference(): string {
      return this.fixture.debugElement.query(By.css('.reference')).nativeElement.textContent.trim();
    }

    get backoutButton(): DebugElement {
      return this.fixture.debugElement.query(By.css('.backout-button'));
    }

    get highlightedButton(): DebugElement {
      return this.fixture.debugElement.query(By.css('[mat-flat-button]'));
    }

    click(element: DebugElement): void {
      element!.nativeElement.click();
      this.fixture.detectChanges();
      flush();
    }

    buttonWithText(text: string): DebugElement {
      return this.fixture.debugElement
        .queryAll(By.css('button'))
        .find(button => button.nativeElement.innerText.trim() === text)!;
    }
  }
});
