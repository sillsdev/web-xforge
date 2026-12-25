import { OverlayContainer } from '@angular/cdk/overlay';
import { ComponentFixture, fakeAsync, flush, TestBed, tick } from '@angular/core/testing';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { MatCheckbox } from '@angular/material/checkbox';
import { MatDialog, MatDialogRef } from '@angular/material/dialog';
import { Canon, VerseRef } from '@sillsdev/scripture';
import { ngfModule } from 'angular-file';
import { Answer } from 'realtime-server/lib/esm/scriptureforge/models/answer';
import { Question } from 'realtime-server/lib/esm/scriptureforge/models/question';
import { SFProjectRole } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-role';
import { TextInfo } from 'realtime-server/lib/esm/scriptureforge/models/text-info';
import { fromVerseRef } from 'realtime-server/lib/esm/scriptureforge/models/verse-ref-data';
import { BehaviorSubject, of, throwError } from 'rxjs';
import { anything, capture, instance, mock, reset, verify, when } from 'ts-mockito';
import { CsvService } from 'xforge-common/csv-service.service';
import { DialogService } from 'xforge-common/dialog.service';
import { RealtimeQuery } from 'xforge-common/models/realtime-query';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { provideTestOnlineStatus } from 'xforge-common/test-online-status-providers';
import { TestOnlineStatusService } from 'xforge-common/test-online-status.service';
import { ChildViewContainerComponent, configureTestingModule, getTestTranslocoModule } from 'xforge-common/test-utils';
import { TestingRetryingRequestService } from 'xforge-common/testing-retrying-request.service';
import { ParatextProject } from '../../core/models/paratext-project';
import { QuestionDoc } from '../../core/models/question-doc';
import { TextsByBookId } from '../../core/models/texts-by-book-id';
import { TransceleratorQuestion } from '../../core/models/transcelerator-question';
import { ParatextNote, ParatextNoteTag, ParatextService } from '../../core/paratext.service';
import { SFProjectService } from '../../core/sf-project.service';
import { ScriptureChooserDialogComponent } from '../../scripture-chooser-dialog/scripture-chooser-dialog.component';
import { CheckingQuestionsService } from '../checking/checking-questions.service';
import { ImportQuestionsConfirmationDialogComponent } from './import-questions-confirmation-dialog/import-questions-confirmation-dialog.component';
import { ImportQuestionsDialogComponent, ImportQuestionsDialogData } from './import-questions-dialog.component';

const mockedProjectService = mock(SFProjectService);
const mockedQuestionsService = mock(CheckingQuestionsService);
const mockedDialogService = mock(DialogService);
const mockedCsvService = mock(CsvService);
const mockedRealtimeQuery: RealtimeQuery<QuestionDoc> = mock(RealtimeQuery);
const mockedParatextService = mock(ParatextService);

describe('ImportQuestionsDialogComponent', () => {
  configureTestingModule(() => ({
    imports: [
      ReactiveFormsModule,
      getTestTranslocoModule(),
      ngfModule,
      ScriptureChooserDialogComponent,
      ImportQuestionsDialogComponent
    ],
    providers: [
      provideTestOnlineStatus(),
      { provide: SFProjectService, useMock: mockedProjectService },
      { provide: CheckingQuestionsService, useMock: mockedQuestionsService },
      { provide: DialogService, useMock: mockedDialogService },
      { provide: CsvService, useMock: mockedCsvService },
      { provide: ParatextService, useMock: mockedParatextService },
      { provide: OnlineStatusService, useClass: TestOnlineStatusService }
    ]
  }));

  let overlayContainer: OverlayContainer;
  beforeEach(() => {
    overlayContainer = TestBed.inject(OverlayContainer);
  });
  afterEach(() => {
    // Prevents 'Error: Test did not clean up its overlay container content.'
    overlayContainer.ngOnDestroy();
  });

  it('shows questions only from the books in the project', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    const questions = env.tableRows;
    expect(questions.length).toBe(2);
    expect(env.getRowReference(questions[0])).toBe('MAT 1:1-3');
    expect(env.getRowQuestion(questions[0])).toBe('Transcelerator question 1:1');
    expect(env.getRowReference(questions[1])).toBe('MAT 1:2');
    expect(env.getRowQuestion(questions[1])).toBe('Transcelerator question 1:2');
    env.click(env.backButton);
  }));

  it('shows questions only from the chapters in the project', fakeAsync(() => {
    const env = new TestEnvironment({
      transceleratorQuestions: [
        { book: 'MAT', startChapter: '1', startVerse: '1', text: 'Question for Matthew 1:1', id: '1' },
        { book: 'MAT', startChapter: '4', startVerse: '1', text: 'Question for Matthew 4:1', id: '2' }
      ]
    });
    env.click(env.importFromTransceleratorButton);

    expect(env.tableRows.length).toBe(1);
    expect(env.getRowReference(env.tableRows[0])).toBe('MAT 1:1');
    env.click(env.backButton);
  }));

  it('lists CSV rows for chapters not in the project as skipped', fakeAsync(() => {
    const env = new TestEnvironment();

    env.selectFileWithContents([
      ['Reference', 'Question'],
      ['MAT 1:1', 'Question for Matthew 1:1'],
      ['MAT 4:1', 'Question for Matthew 4:1'],
      ['LUK 1:1', 'Question for Luke 1:1']
    ]);

    expect(env.headerText).toBe('These rows in the CSV file were invalid and will be skipped.');
    expect(env.tableRows.length).toBe(1);
    expect(env.getColumnTwoText(env.tableRows[0])).toEqual('MAT 4:1');

    env.click(env.continueImportButton);

    expect(env.tableRows.length).toBe(1);
    expect(env.getRowReference(env.tableRows[0])).toBe('MAT 1:1');
    env.click(env.backButton);
  }));

  it('can select questions in the list', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    const questions = env.tableRows;

    expect(env.component.filteredList[0].checked).toBe(false);
    expect(env.selectAllCheckbox.checked).toBe(false);
    expect(env.selectAllCheckbox.indeterminate).toBe(false);

    env.selectQuestion(questions[0]);
    expect(env.component.filteredList[0].checked).toBe(true);
    expect(env.selectAllCheckbox.checked).toBe(false);
    expect(env.selectAllCheckbox.indeterminate).toBe(true);

    // Selecting the second question should also check the select all checkbox
    env.selectQuestion(questions[1]);
    expect(env.component.filteredList[1].checked).toBe(true);
    expect(env.selectAllCheckbox.checked).toBe(true);
    expect(env.selectAllCheckbox.indeterminate).toBe(false);

    // Deselecting the first question should return the checkbox to indeterminate
    env.selectQuestion(questions[0]);
    expect(env.component.filteredList[0].checked).toBe(false);
    expect(env.selectAllCheckbox.checked).toBe(false);
    expect(env.selectAllCheckbox.indeterminate).toBe(true);
    env.click(env.backButton);
  }));

  it('select all selects and deselects all visible questions', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    env.clickSelectAll();
    expect(env.selectAllCheckbox.checked).toBe(true);
    expect(env.selectAllCheckbox.indeterminate).toBe(false);
    expect(env.component.filteredList[0].checked).toBe(true);
    expect(env.component.filteredList[1].checked).toBe(true);

    // Deselect questions
    env.clickSelectAll();
    expect(env.selectAllCheckbox.checked).toBe(false);
    expect(env.selectAllCheckbox.indeterminate).toBe(false);
    expect(env.component.filteredList[0].checked).toBe(false);
    expect(env.component.filteredList[1].checked).toBe(false);

    // Filter then select all
    env.setControlValue(env.component.filterControl, '1:1');
    env.clickSelectAll();
    expect(env.component.filteredList.length).toBe(1);
    expect(env.component.filteredList[0].checked).toBe(true);
    env.click(env.showAllButton);
    expect(env.selectAllCheckbox.checked).toBe(false);
    expect(env.selectAllCheckbox.indeterminate).toBe(true);
    env.clickSelectAll();
    expect(env.component.filteredList[0].checked).toBe(true);
    expect(env.component.filteredList[1].checked).toBe(true);
    env.click(env.backButton);
  }));

  it('can filter questions for text', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(2);
    env.setControlValue(env.component.filterControl, '1:2');
    expect(env.tableRows.length).toBe(1);
    env.click(env.backButton);
  }));

  it('clears text from filter when show all is clicked', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    env.setControlValue(env.component.filterControl, '1:1');
    env.click(env.showAllButton);
    expect(env.component.filterControl.value).toBe('');

    // from and to reference controls are also cleared
    env.setControlValue(env.component.fromControl, '1:2');
    env.setControlValue(env.component.toControl, 'MAT 2:1');
    env.click(env.showAllButton);
    expect(env.component.fromControl.value).toBe('');
    expect(env.component.toControl.value).toBe('');
    env.click(env.backButton);
  }));

  it('can filter questions with verse reference', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(2);
    env.setControlValue(env.component.fromControl, 'MAT 1:2');
    expect(env.tableRows.length).toBe(1);

    // Show 0 question if all questions previous to the input in fromControl
    env.setControlValue(env.component.fromControl, 'MAT 1:3');
    expect(env.tableRows.length).toBe(0);
    env.setControlValue(env.component.fromControl, '');
    expect(env.tableRows.length).toBe(2);

    // Show all question previous to the input in toControl
    env.setControlValue(env.component.toControl, 'MAT 1:1');
    expect(env.tableRows.length).toBe(1);
    env.setControlValue(env.component.toControl, 'MAL 1:1');
    expect(env.tableRows.length).toBe(0);
    env.click(env.backButton);
  }));

  it('show scripture chooser dialog', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    when(env.mockedScriptureChooserMatDialogRef.afterClosed()).thenReturn(of(new VerseRef('MAT 1:1')));
    env.openFromScriptureChooser();
    verify(mockedDialogService.openMatDialog(anything(), anything())).once();
    expect(env.component.fromControl.value).toBe('MAT 1:1');
    env.click(env.backButton);
  }));

  it('prompts for edited questions that have already been imported', fakeAsync(() => {
    const env = new TestEnvironment({ includeAllBooks: true, editedQuestionIds: [1, 4] });
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(4);
    expect(env.component.filteredList[0].checked).toBe(false);
    expect(env.component.filteredList[1].checked).toBe(false);
    expect(env.component.filteredList[2].checked).toBe(false);
    expect(env.component.filteredList[3].checked).toBe(false);

    when(env.mockedImportQuestionsConfirmationDialogRef.afterClosed()).thenReturn(of([false, false]));
    env.clickSelectAll();
    verify(mockedDialogService.openMatDialog(anything(), anything())).once();
    expect(env.tableRows.length).toBe(4);
    expect(env.component.filteredList[0].checked).toBe(false);
    expect(env.component.filteredList[1].checked).toBe(false);
    expect(env.component.filteredList[2].checked).toBe(true);
    expect(env.component.filteredList[3].checked).toBe(true);
    env.click(env.backButton);
  }));

  it('allows updating questions that have been edited in Transcelerator', fakeAsync(() => {
    const env = new TestEnvironment({ includeAllBooks: true, editedQuestionIds: [1, 4] });
    when(env.mockedImportQuestionsConfirmationDialogRef.afterClosed()).thenReturn(of([true, true]));
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(4);
    env.clickSelectAll();
    verify(mockedDialogService.openMatDialog(anything(), anything())).once();
    env.click(env.importSelectedQuestionsButton);
    expect(env.editedTransceleratorQuestionIds).toEqual(['1', '4']);
  }));

  it('should inform the user when Transcelerator version is unsupported', fakeAsync(() => {
    const env = new TestEnvironment({ errorOnFetchQuestions: true });
    env.click(env.importFromTransceleratorButton);
    expect(env.bodyText).toEqual(
      'The version of Transcelerator used in this project is not supported. Please update to at least Transcelerator version 1.5.3.'
    );
    env.click(env.closeButton);
  }));

  it('should import questions that cover a verse range', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    env.selectQuestion(env.tableRows[0]);
    env.click(env.importSelectedQuestionsButton);
    verify(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).once();
    const question = capture(mockedQuestionsService.createQuestion).last()[1];
    expect(question.projectRef).toBe('project01');
    expect(question.text).toBe('Transcelerator question 1:1');
    expect(question.verseRef).toEqual({
      bookNum: 40,
      chapterNum: 1,
      verseNum: 1,
      verse: '1-3'
    });
    expect(question.transceleratorQuestionId).toBe('2');
  }));

  it('should properly import questions that are on a single verse', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    env.selectQuestion(env.tableRows[1]);
    env.click(env.importSelectedQuestionsButton);
    verify(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).once();
    const question = capture(mockedQuestionsService.createQuestion).last()[1];
    expect(question.verseRef).toEqual({
      bookNum: 40,
      chapterNum: 1,
      verseNum: 2,
      verse: undefined
    });
  }));

  it('should show validation error when form is submitted with no questions selected', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    expect(env.errorMessages).toEqual([]);
    env.click(env.importSelectedQuestionsButton);
    expect(env.errorMessages).toEqual(['Select questions to import']);

    env.selectQuestion(env.tableRows[1]);
    expect(env.errorMessages).toEqual([]);
    env.selectQuestion(env.tableRows[1]);
    expect(env.errorMessages).toEqual(['Select questions to import']);

    // Make valid and cleanup dialog
    env.selectQuestion(env.tableRows[1]);
    env.click(env.importSelectedQuestionsButton);
  }));

  it('does not import questions that were selected if they no longer match the filter', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(2);
    expect(env.importSelectedQuestionsButton.textContent).toContain('0');
    env.clickSelectAll();
    expect(env.importSelectedQuestionsButton.textContent).toContain('2');

    env.setControlValue(env.component.fromControl, 'MAT 1:2');
    expect(env.tableRows.length).toBe(1);
    expect(env.importSelectedQuestionsButton.textContent).toContain('1');

    env.click(env.importSelectedQuestionsButton);
    verify(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).once();
  }));

  it('allows canceling the import of questions', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    when(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).thenCall(
      () => new Promise(resolve => setTimeout(resolve, 5000))
    );
    expect(env.tableRows.length).toBe(2);
    expect(env.importSelectedQuestionsButton.textContent).toContain('0');
    env.clickSelectAll();
    expect(env.importSelectedQuestionsButton.textContent).toContain('2');

    // not using env.click(element) because it calls flush() which will not work with the timing in this test
    env.importSelectedQuestionsButton.click();

    tick(4000);
    verify(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).once();

    // cancel while the first question is still being imported
    env.cancelButton.click();
    tick(12000);
    verify(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).once();
  }));

  it('can import from a CSV file', fakeAsync(() => {
    const env = new TestEnvironment();

    const genQuestions = [['Genesis 1:1', 'Question for Genesis 1:1']];
    const matQuestions = Array.from(Array(100), (_, i) => [`MAT 1:${i + 1}`, `Question for Matthew 1:${i + 1}`]);

    env.selectFileWithContents([['Reference', 'Questions'], ...genQuestions, ...matQuestions]);

    expect(env.tableRows.length).toBe(1);
    expect(env.getColumnTwoText(env.tableRows[0])).toEqual('Genesis 1:1');
    env.click(env.continueImportButton);
    env.click(env.backButton);
  }));

  it('can import from an Excel 97-2003 file', fakeAsync(() => {
    const env = new TestEnvironment();

    const genQuestions = [['Genesis 1:1', 'Question for Genesis 1:1']];
    const matQuestions = Array.from(Array(100), (_, i) => [`MAT 1:${i + 1}`, `Question for Matthew 1:${i + 1}`]);

    env.selectFileWithContents([['Reference', 'Questions'], ...genQuestions, ...matQuestions], 'test.xls');

    expect(env.tableRows.length).toBe(1);
    expect(env.getColumnTwoText(env.tableRows[0])).toEqual('Genesis 1:1');
    env.click(env.continueImportButton);
    env.click(env.backButton);
  }));

  it('can import from an Excel 2007 file', fakeAsync(() => {
    const env = new TestEnvironment();

    const genQuestions = [['Genesis 1:1', 'Question for Genesis 1:1']];
    const matQuestions = Array.from(Array(100), (_, i) => [`MAT 1:${i + 1}`, `Question for Matthew 1:${i + 1}`]);

    env.selectFileWithContents([['Reference', 'Questions'], ...genQuestions, ...matQuestions], 'test.xlsx');

    expect(env.tableRows.length).toBe(1);
    expect(env.getColumnTwoText(env.tableRows[0])).toEqual('Genesis 1:1');
    env.click(env.continueImportButton);
    env.click(env.backButton);
  }));

  it('does not import from an Excel file when offline', fakeAsync(() => {
    const env = new TestEnvironment();
    env.testOnlineStatusService.setIsOnline(false);

    const genQuestions = [['Genesis 1:1', 'Question for Genesis 1:1']];
    const matQuestions = Array.from(Array(100), (_, i) => [`MAT 1:${i + 1}`, `Question for Matthew 1:${i + 1}`]);

    env.selectFileWithContents([['Reference', 'Questions'], ...genQuestions, ...matQuestions], 'test.xlsx');

    expect(env.component.errorState).toBe('offline_conversion');
    env.click(env.backButton);
    expect(env.component.status).toBe('initial');
  }));

  it('does not import exact duplicate questions from a CSV file', fakeAsync(() => {
    const question = { data: { text: 'Matthew 1:1 question', verseRef: { bookNum: 40, chapterNum: 1, verseNum: 1 } } };
    const env = new TestEnvironment({ existingQuestions: [question as QuestionDoc] });

    env.selectFileWithContents([
      ['Reference', 'Questions'],
      ['MAT 1:1', 'Matthew 1:1 question']
    ]);

    expect(env.tableRows.length).toBe(1);
    expect(env.getColumnTwoText(env.tableRows[0])).toEqual('Matthew 1:1 question');
    env.selectQuestion(env.tableRows[0]);
    expect(env.footerText).toBe(
      'Note: Some of the selected questions are exact duplicates of questions that are already part of your project. They will not be re-imported.'
    );
    env.click(env.backButton);
  }));

  it('imports a CSV question as new when the same text exists at a different reference', fakeAsync(() => {
    const question = { data: { text: 'Same question', verseRef: { bookNum: 40, chapterNum: 1, verseNum: 1 } } };
    const env = new TestEnvironment({ existingQuestions: [question as QuestionDoc] });

    env.selectFileWithContents([
      ['Reference', 'Questions'],
      ['MAT 1:2', 'Same question']
    ]);

    expect(env.tableRows.length).toBe(1);
    expect(env.component.filteredList[0].sfVersionOfQuestion).toBeUndefined();
    env.selectQuestion(env.tableRows[0]);
    verify(mockedDialogService.openMatDialog(anything(), anything())).never();
    expect(env.footerText).toBe('');

    env.click(env.importSelectedQuestionsButton);
    verify(mockedQuestionsService.createQuestion('project01', anything(), undefined, undefined)).once();
    const createdQuestion = capture(mockedQuestionsService.createQuestion).last()[1];
    expect(createdQuestion.text).toBe('Same question');
    expect(createdQuestion.verseRef).toEqual(jasmine.objectContaining({ bookNum: 40, chapterNum: 1, verseNum: 2 }));
  }));

  it('does not import from a CSV file with unknown columns', fakeAsync(() => {
    const env = new TestEnvironment();

    const genQuestions = [['Genesis 1:1', 'Question for Genesis 1:1']];
    const matQuestions = Array.from(Array(100), (_, i) => [`MAT 1:${i + 1}`, `Question for Matthew 1:${i + 1}`]);

    env.selectFileWithContents([['Col1', 'Col2'], ...genQuestions, ...matQuestions]);

    expect(env.component.errorState).toBe('missing_header_row');
  }));

  it('does not import from an empty CSV file', fakeAsync(() => {
    const env = new TestEnvironment();

    env.selectFileWithContents([]);

    expect(env.component.errorState).toBe('missing_header_row');
  }));

  it('does not import from an Excel 97-2003 file', fakeAsync(() => {
    const env = new TestEnvironment();

    env.selectFileWithContents(undefined, 'test.xls');

    expect(env.component.errorState).toBe('invalid_spreadsheet');
  }));

  it('informs the user when the selected file is not a supported file type', fakeAsync(() => {
    const env = new TestEnvironment();

    env.selectFileThroughFilePicker('questions.txt');

    expect(env.component.errorState).toBe('invalid_file_type');
    expect(env.bodyText).toContain(
      'The file "questions.txt" cannot be imported. Please select a file of one of these types: .csv, .tsv, .xls, and .xlsx'
    );
    verify(mockedCsvService.parse(anything())).never();
    env.click(env.backButton);
    expect(env.component.status).toBe('initial');
  }));

  it('informs the user that Excel files cannot be imported offline when one is selected', fakeAsync(() => {
    const env = new TestEnvironment();
    env.testOnlineStatusService.setIsOnline(false);
    env.fixture.detectChanges();

    env.selectFileThroughFilePicker('questions.xlsx');

    expect(env.component.errorState).toBe('offline_conversion');
    verify(mockedCsvService.convert(anything())).never();
    // The dialog actions are only shown once a question source is chosen, so this checks it was set
    expect(env.closeButton).toBeTruthy();
    env.click(env.backButton);
    expect(env.component.status).toBe('initial');
  }));

  it('accepts a CSV file selected through the file picker', fakeAsync(() => {
    const env = new TestEnvironment();
    when(mockedCsvService.parse(anything())).thenResolve([
      ['Reference', 'Question'],
      ['MAT 1:1', 'Question for Matthew 1:1']
    ]);

    env.selectFileThroughFilePicker('questions.csv');

    expect(env.component.errorState).toBeUndefined();
    expect(env.tableRows.length).toBe(1);
  }));

  it('it informs the user about invalid rows in the CSV file and skips them', fakeAsync(() => {
    const env = new TestEnvironment();

    env.selectFileWithContents([
      ['Reference', 'Questions'],
      ['Lorem ipsum'],
      ['MAT 1:1', ' '],
      ['MAT 1:2', 'Question for MAT 1:2']
    ]);

    expect(env.headerText).toBe('These rows in the CSV file were invalid and will be skipped.');
    const invalidRows = env.tableRows;
    expect(invalidRows.length).toBe(2);
    expect(env.getColumnTwoText(invalidRows[0])).toEqual('Lorem ipsum');
    expect(env.getColumnTwoText(invalidRows[1])).toEqual('MAT 1:1');

    env.click(env.continueImportButton);

    const questionRows = env.tableRows;
    expect(questionRows.length).toBe(1);
    expect(env.getRowReference(env.tableRows[0])).toEqual('MAT 1:2');

    env.click(env.backButton);
  }));

  it('allows reference and questions columns to be anywhere and ignores irrelevant columns', fakeAsync(() => {
    // (also, it infers the book from the file name)
    const env = new TestEnvironment({ includeAllBooks: true });

    const fileContents = [
      ['ID', 'Notes', 'Question', 'Answer', 'Reference'],
      ['id1', 'note 1', 'question 1', 'answer 1', '1:1'],
      ['id2', 'note 2', 'question 2', 'answer 2', '1:2']
    ];
    const filename = 'tq_MAT.tsv'; // this is the format unfoldingWord uses for file names
    env.selectFileWithContents(fileContents, filename);

    expect(env.tableRows.length).toBe(2);
    expect(env.getRowReference(env.tableRows[1])).toEqual('MAT 1:2');
    env.click(env.backButton);
  }));

  it('allows ignores white space and capitalization in question and reference heading', fakeAsync(() => {
    // (also, make sure it doesn't care whether the words are plural)
    const env = new TestEnvironment({ includeAllBooks: true });

    const fileContents = [
      ['ID', 'Notes', ' QUestions ', 'Answer', ' references '],
      ['id1', 'note 1', 'question 1', 'answer 1', '1:1'],
      ['id2', 'note 2', 'question 2', 'answer 2', '1:2']
    ];
    const filename = 'tq_GEN.tsv'; // this is the format unfoldingWord uses for file names
    env.selectFileWithContents(fileContents, filename);

    expect(env.tableRows.length).toBe(2);
    expect(env.getRowReference(env.tableRows[1])).toEqual('GEN 1:2');
    env.click(env.backButton);
  }));

  it('informs when there are no questions', fakeAsync(() => {
    const env = new TestEnvironment({ transceleratorQuestions: [] });
    env.click(env.importFromTransceleratorButton);
    expect(env.bodyText).toBe('There are no questions for the books in this project.');
    env.click(env.closeButton);
  }));

  it('does not say there are no questions when there are questions', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    expect(env.bodyText).not.toContain('There are no questions for the books in this project.');
    env.click(env.backButton);
  }));

  it('infinite scrolls questions', fakeAsync(() => {
    const questions: TransceleratorQuestion[] = Array.from(Array(200), (_, i) => ({
      book: 'MAT',
      startChapter: '1',
      startVerse: i + 1 + '',
      text: 'Question for verse ' + (i + 1),
      id: 'id_' + (i + 1)
    }));
    const env = new TestEnvironment({ transceleratorQuestions: questions });
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(100);
    env.scrollDialogContentBodyToBottom();
    expect(env.tableRows.length).toBe(125);
    env.scrollDialogContentBodyToBottom();
    expect(env.tableRows.length).toBe(150);
    env.click(env.backButton);
  }));

  it('shows all questions again when show all is clicked after scrolling a filtered list', fakeAsync(() => {
    const questions: TransceleratorQuestion[] = Array.from(Array(200), (_, i) => ({
      book: 'MAT',
      startChapter: '1',
      startVerse: i + 1 + '',
      text: 'Question for verse ' + (i + 1),
      id: 'id_' + (i + 1)
    }));
    const env = new TestEnvironment({ transceleratorQuestions: questions });
    env.click(env.importFromTransceleratorButton);
    expect(env.tableRows.length).toBe(100);

    env.setControlValue(env.component.filterControl, 'unknown word');
    expect(env.tableRows.length).toBe(0);
    // Scrolling (e.g. horizontally) while no questions match the filter
    env.scrollDialogContentBodyToBottom();

    env.click(env.showAllButton);
    expect(env.component.filterControl.value).toBe('');
    expect(env.tableRows.length).toBe(100);
    env.click(env.backButton);
  }));

  it('does not try to load transcelerator questions when the user is online', fakeAsync(() => {
    const env = new TestEnvironment({ offline: true });
    expect(env.importFromTransceleratorButton.disabled).toBe(true);
    expect(env.errorMessages[0]).toEqual('Importing from Transcelerator is not available offline.');
    env.setOnline(true);
    expect(env.importFromTransceleratorButton.disabled).toBe(false);
    expect(env.errorMessages).toEqual([]);
    env.click(env.importFromTransceleratorButton);
    env.click(env.backButton);
  }));

  it('has a close button on the initial view', fakeAsync(() => {
    const env = new TestEnvironment();
    expect(env.overlayContainerElement.hasChildNodes()).toBeTrue();
    env.click(env.closeButton);
    expect(env.overlayContainerElement.hasChildNodes()).withContext('close button closes dialog').toBeFalse();
  }));

  it('resets all fields when going back to the initial view', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    env.setControlValue(env.component.fromControl, 'MAT 1:1');
    env.setControlValue(env.component.toControl, 'MAT 28:100');
    env.setControlValue(env.component.filterControl, 'filter text');

    // SUT
    env.click(env.backButton);
    expect(env.component.questionList.length).toBe(0);
    env.click(env.importFromTransceleratorButton);
    expect(env.component.fromControl.value).toBe('');
    expect(env.component.toControl.value).toBe('');
    expect(env.component.filterControl.value).toBe('');
  }));

  it('informs the user when no questions match the filter', fakeAsync(() => {
    const env = new TestEnvironment();
    env.click(env.importFromTransceleratorButton);
    env.setControlValue(env.component.filterControl, 'blah blah');
    expect(env.bodyText).toContain('No questions match the filter.');
  }));

  describe('Import from Paratext', () => {
    it('disables import button when user is offline', fakeAsync(() => {
      const env = new TestEnvironment({ offline: true });
      expect(env.importFromParatextButton.disabled).toBe(true);
      expect(env.errorMessages[1]).toEqual('Importing from Paratext is not available offline.');

      // simulate going back online
      env.setOnline(true);
      expect(env.importFromParatextButton.disabled).toBe(false);
    }));

    it('collects unique Paratext tags in alphabetical order', fakeAsync(() => {
      const env = new TestEnvironment();
      const tagAlpha: ParatextNoteTag = { id: 1, name: 'Alpha' };
      const tagBeta: ParatextNoteTag = { id: 3, name: 'Beta' };
      const tagGamma: ParatextNoteTag = { id: 2, name: 'Gamma' };
      const notes: ParatextNote[] = [
        {
          id: 'note-1',
          verseRef: 'MAT 1:1',
          comments: [
            { verseRef: 'MAT 1:1', content: '<p>Alpha</p>', tag: tagGamma },
            { verseRef: 'MAT 1:1', content: '<p>Alpha again</p>', tag: tagAlpha }
          ]
        },
        {
          id: 'note-2',
          verseRef: 'MAT 1:2',
          comments: [
            { verseRef: 'MAT 1:2', content: '<p>Beta</p>', tag: tagBeta },
            { verseRef: 'MAT 1:2', content: '<p>Beta duplicate</p>', tag: tagBeta }
          ]
        }
      ];

      const tags = env.collectParatextTagOptions(env.component, notes);

      expect(tags.length).toBe(3);
      expect(tags.map(tag => tag.name)).toEqual(['Alpha', 'Beta', 'Gamma']);
      expect(tags.map(tag => tag.id)).toEqual([1, 3, 2]);
    }));

    it('shows a message when no notes have tagged comments', fakeAsync(() => {
      const env = new TestEnvironment();
      const notes: ParatextNote[] = [
        {
          id: 'note-1',
          verseRef: 'MAT 1:1',
          comments: [{ verseRef: 'MAT 1:1', content: '<p>Note without tag</p>' }]
        }
      ];
      env.setParatextNotes(env.component, notes);
      env.setParatextTagOptions(env.component, env.collectParatextTagOptions(env.component, notes));
      env.component.questionSource = 'paratext';
      env.component.showParatextTagSelector = true;
      env.component.selectedParatextTagId = null;
      env.component.errorState = undefined;

      env.fixture.detectChanges();
      tick();

      expect(env.component.status).toBe('paratext_tag_selection');
      expect(env.getParatextTagMessage()).toBe('There are no tagged notes available to import.');
    }));

    it('converts Paratext notes for the selected tag into questions', fakeAsync(() => {
      const tagQuestions: ParatextNoteTag = { id: 7, name: 'Questions' };
      const notes: ParatextNote[] = [
        {
          id: 'note-1',
          verseRef: 'MAT 1:1',
          comments: [
            { verseRef: 'MAT 1:1', content: '<p>Question <strong>text</strong></p>', tag: { id: 6, name: 'Other' } },
            { verseRef: 'MAT 1:1', content: " <p>This comment's text will not be used</p> ", tag: tagQuestions }
          ]
        },
        {
          id: 'note-2',
          verseRef: 'MAT 1:2',
          comments: [{ verseRef: 'MAT 1:2', content: '<p>Question 2</p>', tag: tagQuestions }]
        },
        {
          id: 'note-3',
          verseRef: 'MAT 1:3',
          comments: [
            { verseRef: 'MAT 1:3', content: '<p>Question 3</p>', tag: { id: 6, name: 'Other' } },
            { verseRef: 'MAT 1:3', content: '', tag: tagQuestions }
          ]
        },
        {
          id: 'note-4',
          verseRef: 'GEN 1:1',
          comments: [{ verseRef: 'GEN 1:1', content: '<p>Different book (note not converted)</p>', tag: tagQuestions }]
        },
        {
          id: 'note-5',
          verseRef: 'MAT 1:4',
          comments: [
            { verseRef: 'MAT 1:4', content: '<p>Changed tag (note not converted)</p>', tag: tagQuestions },
            { verseRef: 'MAT 1:4', content: '', tag: { id: 6, name: 'Other' } }
          ]
        }
      ];
      const preexistingQuestion = TestEnvironment.createQuestionDocWithSource(
        'paratext',
        'note-1',
        new VerseRef('MAT 1:1'),
        'text'
      );
      const env = new TestEnvironment({ existingQuestions: [preexistingQuestion], paratextNotes: notes });
      env.setParatextNotes(env.component, notes);
      env.setParatextTagOptions(env.component, env.collectParatextTagOptions(env.component, notes));
      env.component.selectedParatextTagId = tagQuestions.id;
      env.component.questionSource = 'paratext';
      env.component.showParatextTagSelector = true;

      void env.component.confirmParatextTagSelection();
      tick();
      env.fixture.detectChanges();

      expect(env.component.status).toBe('filter_notes');
      expect(env.component.filteredList.length).toBe(3);

      // Verify a note that has already been imported
      const note1 = env.component.filteredList[0];
      expect(note1.question.id).toBe('note-1');
      expect(note1.question.text).toBe('Question text');
      expect(note1.sfVersionOfQuestion).not.toBeUndefined();

      expect(env.component.showDuplicateImportNote).toBeFalse();
      note1.checked = true;
      expect(env.component.showDuplicateImportNote).toBeTrue();

      // Verify a simple note
      const note2 = env.component.filteredList[1];
      expect(note2.question.id).toBe('note-2');
      expect(note2.question.text).toBe('Question 2');
      expect(note2.sfVersionOfQuestion).toBeUndefined();

      // Verify a note that has a changed tag
      const note3 = env.component.filteredList[2];
      expect(note3.question.id).toBe('note-3');
      expect(note3.question.text).toBe('Question 3');
      expect(note3.sfVersionOfQuestion).toBeUndefined();
    }));

    it('does not match a Paratext note to a Transcelerator question with the same ID', fakeAsync(() => {
      const tagQuestions: ParatextNoteTag = { id: 7, name: 'Questions' };
      const notes: ParatextNote[] = [
        {
          id: '2',
          verseRef: 'MAT 1:1',
          comments: [{ verseRef: 'MAT 1:1', content: '<p>Note question</p>', tag: tagQuestions }]
        }
      ];
      const transceleratorQuestion = TestEnvironment.createQuestionDocWithSource(
        'transcelerator',
        '2',
        new VerseRef('MAT 1:1'),
        'Transcelerator question'
      );
      const env = new TestEnvironment({ existingQuestions: [transceleratorQuestion], paratextNotes: notes });
      env.setParatextNotes(env.component, notes);
      env.setParatextTagOptions(env.component, env.collectParatextTagOptions(env.component, notes));
      env.component.selectedParatextTagId = tagQuestions.id;
      env.component.questionSource = 'paratext';
      env.component.showParatextTagSelector = true;

      void env.component.confirmParatextTagSelection();
      tick();
      env.fixture.detectChanges();

      expect(env.component.filteredList.length).toBe(1);
      expect(env.component.filteredList[0].sfVersionOfQuestion).toBeUndefined();
    }));

    it('shows an error when no Paratext project can be found', fakeAsync(() => {
      const env = new TestEnvironment({ paratextProjects: [], paratextNotes: [] });

      env.click(env.importFromParatextButton);

      expect(env.component.errorState).toBe('paratext_tag_load_error');
      expect(env.component.status).toBe('paratext_tag_load_error');
      expect(env.getParatextTagOptions(env.component).length).toBe(0);
    }));
  });
});

class TestEnvironment {
  fixture: ComponentFixture<ChildViewContainerComponent>;
  component: ImportQuestionsDialogComponent;
  dialogRef: MatDialogRef<ImportQuestionsDialogComponent>;
  readonly testOnlineStatusService: TestOnlineStatusService = TestBed.inject(
    OnlineStatusService
  ) as TestOnlineStatusService;
  mockedScriptureChooserMatDialogRef = mock<MatDialogRef<ScriptureChooserDialogComponent>>(MatDialogRef);
  mockedImportQuestionsConfirmationDialogRef =
    mock<MatDialogRef<ImportQuestionsConfirmationDialogComponent>>(MatDialogRef);
  editedTransceleratorQuestionIds: string[] = [];
  online$ = new BehaviorSubject<boolean>(true);

  private questions: TransceleratorQuestion[] = [
    {
      book: 'GEN',
      startChapter: '41',
      startVerse: '39',
      endChapter: '42',
      endVerse: '2',
      text: 'This proposal pleased Pharaoh and all his servants',
      id: '1'
    },
    {
      book: 'GEN',
      startChapter: '43',
      startVerse: '1',
      text: 'Now the famine was severe in the land.',
      id: '4'
    },
    {
      book: 'MAT',
      startChapter: '1',
      startVerse: '1',
      endVerse: '3',
      text: 'Transcelerator question 1:1',
      id: '2'
    },
    {
      book: 'MAT',
      startChapter: '1',
      startVerse: '2',
      text: 'Transcelerator question 1:2',
      id: '3'
    }
  ];

  private existingQuestions: QuestionDoc[] = [];
  private errorOnFetchQuestions: boolean;

  constructor(
    options: {
      includeAllBooks?: boolean;
      errorOnFetchQuestions?: boolean;
      editedQuestionIds?: number[];
      transceleratorQuestions?: TransceleratorQuestion[];
      offline?: boolean;
      existingQuestions?: QuestionDoc[];
      paratextProjects?: ParatextProject[];
      paratextNotes?: ParatextNote[];
      paratextNotesError?: Error;
    } = {}
  ) {
    this.questions = options.transceleratorQuestions || this.questions;
    this.errorOnFetchQuestions = !!options.errorOnFetchQuestions;

    this.fixture = TestBed.createComponent(ChildViewContainerComponent);

    if (options.offline === true) {
      this.setOnline(false);
    }

    if (options.editedQuestionIds) {
      this.simulateTransceleratorQuestionsAlreadyExisting(options.editedQuestionIds || []);
    }
    if (options.existingQuestions) {
      this.existingQuestions = options.existingQuestions;
    }
    this.setupParatext(options.paratextProjects, options.paratextNotes, options.paratextNotesError);
    this.setupTransceleratorQuestions();

    const gen: TextInfo = {
      bookNum: 1,
      chapters: [
        { number: 1, lastVerse: 31, isValid: true, permissions: {} },
        { number: 41, lastVerse: 57, isValid: true, permissions: {} },
        { number: 43, lastVerse: 34, isValid: true, permissions: {} }
      ],
      hasSource: false,
      permissions: {}
    };
    const mat: TextInfo = {
      bookNum: 40,
      chapters: [{ number: 1, lastVerse: 5, isValid: true, permissions: {} }],
      hasSource: false,
      permissions: {}
    };
    const textsByBookId: TextsByBookId = {};
    textsByBookId[Canon.bookNumberToId(mat.bookNum)] = mat;
    if (options.includeAllBooks) {
      textsByBookId[Canon.bookNumberToId(gen.bookNum)] = gen;
    }
    const configData: ImportQuestionsDialogData = {
      userId: 'user01',
      projectId: 'project01',
      textsByBookId
    };
    const config = { data: configData };
    this.dialogRef = TestBed.inject(MatDialog).open(ImportQuestionsDialogComponent, config);
    this.component = this.dialogRef.componentInstance;

    when(mockedDialogService.openMatDialog(ScriptureChooserDialogComponent, anything())).thenReturn(
      instance<MatDialogRef<ScriptureChooserDialogComponent>>(this.mockedScriptureChooserMatDialogRef)
    );
    when(mockedDialogService.openMatDialog(ImportQuestionsConfirmationDialogComponent, anything())).thenReturn(
      instance<MatDialogRef<ImportQuestionsConfirmationDialogComponent>>(
        this.mockedImportQuestionsConfirmationDialogRef
      )
    );
    when(mockedQuestionsService.createQuestion(anything(), anything(), anything(), anything())).thenResolve();
    this.fixture.detectChanges();
    tick();
  }

  get overlayContainerElement(): HTMLElement {
    return this.fixture.nativeElement.parentElement.querySelector('.cdk-overlay-container');
  }

  get importFromTransceleratorButton(): HTMLButtonElement {
    return this.overlayContainerElement.querySelector('mat-card:first-child button') as HTMLButtonElement;
  }

  get importFromCsvFile(): HTMLButtonElement {
    return this.overlayContainerElement.querySelector('mat-card:nth-child(2) button') as HTMLButtonElement;
  }

  get importFromParatextButton(): HTMLButtonElement {
    return this.overlayContainerElement.querySelector('mat-card:nth-child(3) button') as HTMLButtonElement;
  }

  get tableRows(): HTMLElement[] {
    return Array.from(this.table.querySelectorAll('tbody tr')).map(r => r as HTMLElement);
  }

  get table(): HTMLElement {
    return this.overlayContainerElement.querySelector('table') as HTMLElement;
  }

  get selectAllCheckbox(): MatCheckbox {
    return this.component.selectAllCheckbox;
  }

  get dialogContentBody(): HTMLElement {
    return this.overlayContainerElement.querySelector('.dialog-content-body') as HTMLElement;
  }

  get bodyText(): string {
    return this.dialogContentBody.textContent || '';
  }

  getParatextTagMessage(): string {
    const element = this.overlayContainerElement.querySelector('.paratext-tag-selection-message');
    if (element == null) {
      return '';
    }
    const text = element.textContent;
    return text != null ? text.trim() : '';
  }

  get errorMessages(): string[] {
    return Array.from(
      this.overlayContainerElement.querySelectorAll('mat-error, .error-text, .offline-notice .notice-content')
    ).map(node => (node.textContent || '').trim());
  }

  get importSelectedQuestionsButton(): HTMLButtonElement {
    return this.overlayContainerElement.querySelector('#import-button') as HTMLButtonElement;
  }

  get cancelButton(): HTMLButtonElement {
    return this.getButtonByText('Cancel');
  }

  get showAllButton(): HTMLButtonElement {
    return this.getButtonByText('Show All');
  }

  get backButton(): HTMLButtonElement {
    return this.getButtonByText('Back');
  }

  get closeButton(): HTMLButtonElement {
    return this.getButtonByText('Close');
  }

  get continueImportButton(): HTMLButtonElement {
    return this.getButtonByText('Continue Import');
  }

  get nextButton(): HTMLButtonElement {
    return this.getButtonByText('Next');
  }

  get headerText(): string {
    return this.overlayContainerElement.querySelector('.dialog-content-header')?.textContent?.trim() || '';
  }

  get footerText(): string {
    return this.overlayContainerElement.querySelector('.dialog-content-footer')?.textContent?.trim() || '';
  }

  private getButtonByText(text: string): HTMLButtonElement {
    return Array.from(this.overlayContainerElement.querySelectorAll('button')).find(
      button => button.textContent!.trim().toLowerCase() === text.toLowerCase()
    ) as HTMLButtonElement;
  }

  clickSelectAll(): void {
    this.click(this.selectAllCheckbox._inputElement.nativeElement);
  }

  openFromScriptureChooser(): void {
    this.click(this.overlayContainerElement.querySelector('#from-btn') as HTMLInputElement);
  }

  setOnline(value: boolean): void {
    this.online$.next(value);
    this.testOnlineStatusService.setIsOnline(value);
    tick();
    this.fixture.detectChanges();
  }

  setControlValue(control: FormControl<string | null>, value: string): void {
    control.setValue(value);
    tick();
    this.fixture.detectChanges();
  }

  getRowReference(row: HTMLElement): string {
    return row.querySelector('td mat-checkbox .mdc-label')?.textContent?.trim() || '';
  }

  getRowQuestion(row: HTMLElement): string {
    return row.querySelector('td:last-child')?.textContent || '';
  }

  getColumnTwoText(row: HTMLElement): string {
    return row.querySelector('td:nth-child(2)')?.textContent || '';
  }

  selectQuestion(row: HTMLElement): void {
    this.click(row.querySelector('td mat-checkbox input') as HTMLInputElement);
  }

  scrollDialogContentBodyToBottom(): void {
    const scrollElement = this.dialogContentBody;
    scrollElement.scrollTo({ top: scrollElement.scrollHeight - scrollElement.clientHeight });
    // unfortunately the scroll event doesn't fire in the tests, so fire it manually
    this.component.dialogScroll();
    this.fixture.detectChanges();
    tick();
  }

  selectFileWithContents(contents: string[][] | undefined, filename = 'filename.csv'): void {
    when(mockedCsvService.parse(anything())).thenResolve(contents ?? []);
    when(mockedCsvService.convert(anything())).thenResolve(contents);
    this.component.fileSelected({ name: filename } as File);
    tick();
    this.fixture.detectChanges();
  }

  /** Selects a file through the hidden file input, so angular-file applies its accept filter. */
  selectFileThroughFilePicker(filename: string): void {
    const input = this.importFromCsvFile.querySelector('input[type=file]') as HTMLInputElement;
    const dataTransfer = new DataTransfer();
    dataTransfer.items.add(new File(['contents'], filename));
    input.files = dataTransfer.files;
    input.dispatchEvent(new Event('change'));
    tick();
    this.fixture.detectChanges();
  }

  click(element: HTMLElement): void {
    element.click();
    tick();
    this.fixture.detectChanges();
    flush();
  }

  private simulateTransceleratorQuestionsAlreadyExisting(ids: number[]): void {
    ids.forEach(id => {
      const doc: TransceleratorQuestion = this.questions.find(question => question.id === id + '')!;
      const verse = doc.endVerse && !doc.endChapter ? doc.startVerse + '-' + doc.endVerse : doc.startVerse;
      this.existingQuestions.push({
        data: {
          text: doc.text + ' [before edit]',
          transceleratorQuestionId: doc.id,
          answers: [] as Answer[],
          verseRef: fromVerseRef(new VerseRef(doc.book, doc.startChapter, verse))
        } as Question,
        submitJson0Op: (_: any) => {
          this.editedTransceleratorQuestionIds.push(doc.id);
        },
        getAnswers: () => [] as Answer[]
      } as QuestionDoc);
    });
  }

  collectParatextTagOptions(component: ImportQuestionsDialogComponent, notes: ParatextNote[]): ParatextNoteTag[] {
    return (
      component as unknown as { collectParatextTagOptions(notes: ParatextNote[]): ParatextNoteTag[] }
    ).collectParatextTagOptions(notes);
  }

  setParatextNotes(component: ImportQuestionsDialogComponent, notes: ParatextNote[]): void {
    (component as unknown as { paratextNotes: ParatextNote[] }).paratextNotes = notes;
  }

  setParatextTagOptions(component: ImportQuestionsDialogComponent, tags: ParatextNoteTag[]): void {
    (component as unknown as { paratextTagOptions: ParatextNoteTag[] }).paratextTagOptions = tags;
  }

  getParatextTagOptions(component: ImportQuestionsDialogComponent): ParatextNoteTag[] {
    return (component as unknown as { paratextTagOptions: ParatextNoteTag[] }).paratextTagOptions;
  }

  static createQuestionDocWithSource(
    source: 'transcelerator' | 'paratext',
    sourceId: string,
    verse: VerseRef,
    text: string
  ): QuestionDoc {
    return {
      data: {
        transceleratorQuestionId: source === 'transcelerator' ? sourceId : undefined,
        paratextNoteId: source === 'paratext' ? sourceId : undefined,
        verseRef: fromVerseRef(verse),
        text,
        answers: [] as Answer[]
      } as Question,
      submitJson0Op: () => Promise.resolve(),
      getAnswers: () => [] as Answer[]
    } as unknown as QuestionDoc;
  }

  private setupParatext(
    projects: ParatextProject[] | undefined,
    notes: ParatextNote[] | undefined,
    notesError: Error | undefined
  ): void {
    reset(mockedParatextService);
    const defaultProjects: ParatextProject[] = [
      {
        paratextId: `pt-project01`,
        name: 'Project 01',
        shortName: 'P01',
        languageTag: 'en',
        projectId: 'project01',
        isConnectable: false,
        isConnected: true,
        hasUserRoleChanged: false,
        hasUpdate: false,
        role: SFProjectRole.ParatextObserver
      }
    ];
    when(mockedParatextService.getProjects()).thenResolve(projects ?? defaultProjects);
    if (notesError !== undefined) {
      when(mockedParatextService.getNotes(anything())).thenReject(notesError);
    } else {
      when(mockedParatextService.getNotes(anything())).thenResolve(notes ?? []);
    }
  }

  private setupTransceleratorQuestions(): void {
    if (this.errorOnFetchQuestions) {
      when(mockedProjectService.transceleratorQuestions('project01', anything())).thenCall(() =>
        TestingRetryingRequestService.createRequest(throwError(() => new Error('Transcelerator version unsupported')))
      );
    } else {
      when(mockedProjectService.transceleratorQuestions('project01', anything())).thenCall(() =>
        TestingRetryingRequestService.createRequest(of(this.questions), this.online$)
      );
    }
    when(mockedRealtimeQuery.docs).thenReturn(this.existingQuestions);
    when(mockedQuestionsService.queryQuestions('project01', anything(), anything())).thenResolve(
      instance(mockedRealtimeQuery)
    );
  }
}
