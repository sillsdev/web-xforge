import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Range } from 'quill';
import { BehaviorSubject } from 'rxjs';
import { anything, instance, mock, verify, when } from 'ts-mockito';
import { configureTestingModule } from 'xforge-common/test-utils';
import { TextDocId } from '../../../../../core/models/text-doc';
import { EditorReadyService } from '../base-services/editor-ready.service';
import { LynxEditor, LynxTextModelConverter } from '../lynx-editor';
import { LynxEditorAdapterFactory, TestLynxEditorAdapterFactory } from '../lynx-editor-adapter-factory';
import { LynxInsight } from '../lynx-insight';
import { LynxInsightStateService } from '../lynx-insight-state.service';
import { QuillEditorReadyService } from '../quill-services/quill-editor-ready.service';
import {
  LynxInsightScrollPositionIndicatorComponent,
  SCROLL_POSITION_RESIZE_DEBOUNCE_MS
} from './lynx-insight-scroll-position-indicator.component';

const mockInsightStateService = mock(LynxInsightStateService);
const mockEditorReadyService = mock(QuillEditorReadyService);

describe('LynxInsightScrollPositionIndicatorComponent', () => {
  configureTestingModule(() => ({
    imports: [LynxInsightScrollPositionIndicatorComponent],
    providers: [
      { provide: LynxInsightStateService, useMock: mockInsightStateService },
      { provide: EditorReadyService, useMock: mockEditorReadyService },
      { provide: LynxEditorAdapterFactory, useClass: TestLynxEditorAdapterFactory }
    ]
  }));

  let env: TestEnvironment;

  afterEach(() => {
    env.fixture.destroy();
    env.editorRoot.remove();
  });

  it('should position insights using editor positions', () => {
    env = new TestEnvironment();
    // Simulate one note embed before the insight, which shifts editor positions by one
    when(env.mockTextModelConverter.dataRangeToEditorRange(anything())).thenCall((range: Range) => ({
      index: range.index + 1,
      length: range.length
    }));
    env.component.lynxTextModelConverter = instance(env.mockTextModelConverter);

    env.init();

    verify(env.mockLynxEditor.getBounds(11, 1)).once();
    verify(env.mockLynxEditor.getBounds(10, 1)).never();
    expect(env.component.scrollPositions).toEqual([{ id: 'insight-1', type: 'warning', percent: 25 }]);
  });

  it('should fall back to data positions when no text model converter is set', () => {
    env = new TestEnvironment();

    env.init();

    verify(env.mockLynxEditor.getBounds(10, 1)).once();
  });

  it('positions a marker for each insight', async () => {
    env = new TestEnvironment();
    env.init();
    await env.settle();

    expect(env.markerPositions).toEqual(['25%']);
  });

  it('moves the markers when the editor is resized without the window being resized', async () => {
    env = new TestEnvironment();
    env.init();
    await env.settle();
    expect(env.markerPositions).toEqual(['25%']);

    // Like a neighbouring editor pane being hidden or shown, which reflows the text
    env.editorRoot.style.width = '800px';
    await env.settle();

    expect(env.markerPositions).toEqual(['12.5%']);
  });

  it('keeps the marker positions when the editor is hidden', async () => {
    env = new TestEnvironment();
    env.init();
    await env.settle();
    expect(env.markerPositions).toEqual(['25%']);

    // Like switching to another tab in the same pane
    env.editorRoot.style.display = 'none';
    await env.settle();

    expect(env.markerPositions).toEqual(['25%']);
  });
});

class TestEnvironment {
  readonly mockLynxEditor = mock<LynxEditor>();
  readonly mockTextModelConverter = mock<LynxTextModelConverter>();
  readonly fixture: ComponentFixture<LynxInsightScrollPositionIndicatorComponent>;
  readonly component: LynxInsightScrollPositionIndicatorComponent;
  readonly editorRoot: HTMLElement = document.createElement('div');
  readonly insight: LynxInsight = {
    id: 'insight-1',
    type: 'warning',
    textDocId: new TextDocId('project01', 1, 1),
    range: { index: 10, length: 5 },
    code: 'code',
    source: 'source',
    description: 'description'
  };

  constructor() {
    this.editorRoot.style.width = '400px';
    this.editorRoot.style.height = '400px';
    document.body.appendChild(this.editorRoot);

    when(this.mockLynxEditor.getEditor()).thenReturn({} as any);
    when(this.mockLynxEditor.getRoot()).thenReturn(this.editorRoot);
    when(this.mockLynxEditor.getScrollingContainer()).thenReturn(this.editorRoot);
    // The insight moves up as the editor widens, as text does when it reflows into fewer lines
    when(this.mockLynxEditor.getBounds(anything(), anything())).thenCall(() => ({
      top: 40000 / this.editorRoot.clientWidth
    }));
    when(mockEditorReadyService.listenEditorReadyState(anything())).thenReturn(new BehaviorSubject(true));
    when(mockInsightStateService.filteredChapterInsights$).thenReturn(new BehaviorSubject([this.insight]));

    this.fixture = TestBed.createComponent(LynxInsightScrollPositionIndicatorComponent);
    this.component = this.fixture.componentInstance;
    this.component.editor = instance(this.mockLynxEditor) as any;
  }

  /** Runs ngOnInit, so call this after setting the component's inputs. */
  init(): void {
    // Rely on the zone to render updates, as the app does, rather than calling detectChanges() after each step
    this.fixture.autoDetectChanges();
  }

  get markerPositions(): string[] {
    const markers = (this.fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('.indicator');
    return Array.from(markers).map(marker => marker.style.getPropertyValue('--scroll-position-percent').trim());
  }

  /**
   * Waits for the ResizeObserver to report and for the component's resize debounce to pass. ResizeObserver runs on real
   * frames, which fakeAsync cannot advance, so this waits in real time.
   */
  async settle(): Promise<void> {
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    await new Promise(resolve => setTimeout(resolve, SCROLL_POSITION_RESIZE_DEBOUNCE_MS + 50));
  }
}
