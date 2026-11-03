import { NgClass } from '@angular/common';
import { Component, DestroyRef, Input, NgZone, OnInit } from '@angular/core';
import { LynxInsightType } from 'realtime-server/lib/esm/scriptureforge/models/lynx-insight';
import { combineLatest, filter, map, startWith, switchMap } from 'rxjs';
import { fromElementResize, quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { EditorReadyService } from '../base-services/editor-ready.service';
import { LynxableEditor, LynxEditor, LynxTextModelConverter } from '../lynx-editor';
import { LynxEditorAdapterFactory } from '../lynx-editor-adapter-factory';
import { LynxInsight } from '../lynx-insight';
import { LynxInsightStateService } from '../lynx-insight-state.service';

interface LynxInsightScrollPosition {
  id: string;
  type: LynxInsightType;
  percent: number | undefined;
}

/** How long the editor must stop resizing before the scroll markers are repositioned. */
export const SCROLL_POSITION_RESIZE_DEBOUNCE_MS = 200;

@Component({
  selector: 'app-lynx-insight-scroll-position-indicator',
  templateUrl: './lynx-insight-scroll-position-indicator.component.html',
  styleUrl: './lynx-insight-scroll-position-indicator.component.scss',
  imports: [NgClass]
})
export class LynxInsightScrollPositionIndicatorComponent implements OnInit {
  @Input() set editor(value: LynxableEditor | undefined) {
    this.lynxEditor = value == null ? undefined : this.lynxEditorAdapterFactory.getAdapter(value);
  }

  @Input() lynxTextModelConverter?: LynxTextModelConverter;

  scrollPositions: LynxInsightScrollPosition[] = [];

  private lynxEditor?: LynxEditor;

  constructor(
    private readonly destroyRef: DestroyRef,
    private readonly editorInsightState: LynxInsightStateService,
    private readonly editorReadyService: EditorReadyService,
    private readonly lynxEditorAdapterFactory: LynxEditorAdapterFactory,
    private readonly ngZone: NgZone
  ) {}

  ngOnInit(): void {
    if (this.lynxEditor == null) {
      return;
    }

    combineLatest([
      this.editorReadyService.listenEditorReadyState(this.lynxEditor.getEditor()).pipe(filter(loaded => loaded)),
      // Watch the editor root, as the action prompt does: it holds the text, and a change in its width is what reflows
      // the text and moves the insights. (In the Quill adapter it is also the scrolling container.)
      fromElementResize(this.lynxEditor.getRoot(), this.ngZone, SCROLL_POSITION_RESIZE_DEBOUNCE_MS).pipe(
        startWith(undefined)
      )
    ])
      .pipe(
        switchMap(() => this.editorInsightState.filteredChapterInsights$),
        map(insights => insights.map(insight => this.getScrollPosition(insight, this.lynxEditor!))),
        quietTakeUntilDestroyed(this.destroyRef)
      )
      .subscribe(scrollPositions => {
        this.scrollPositions = scrollPositions;
      });
  }

  /**
   * Gets a map of insight id -> vertical scroll position as a percent of the total scroll height.
   */
  private getScrollPosition(insight: LynxInsight, editor: LynxEditor): LynxInsightScrollPosition {
    const scrollPosition: LynxInsightScrollPosition = {
      id: insight.id,
      type: insight.type,
      percent: undefined
    };

    if (insight.range != null) {
      const container = editor.getScrollingContainer();
      const editorIndex: number =
        this.lynxTextModelConverter?.dataRangeToEditorRange(insight.range).index ?? insight.range.index;
      const bounds = editor.getBounds(editorIndex, 1);
      const absoluteTop = bounds.top + container.scrollTop; // Absolute position (viewport-relative + scroll offset)
      scrollPosition.percent = (absoluteTop / container.scrollHeight) * 100;
    }

    return scrollPosition;
  }
}
