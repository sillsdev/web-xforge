import { DestroyRef, Inject, Injectable } from '@angular/core';
import {
  Diagnostic,
  DiagnosticsChanged,
  DiagnosticSeverity,
  DocumentChanges,
  DocumentData,
  DocumentManager,
  DocumentReader,
  Position,
  Workspace
} from '@sillsdev/lynx';
import { ScriptureDeltaDocument } from '@sillsdev/lynx-delta';
import { Canon } from '@sillsdev/scripture';
import { groupBy } from 'lodash-es';
import Delta, { Op } from 'quill-delta';
import { LynxConfig } from 'realtime-server/lib/esm/scriptureforge/models/lynx-config';
import { LynxInsightType } from 'realtime-server/lib/esm/scriptureforge/models/lynx-insight';
import { getTextDocId, TextData } from 'realtime-server/lib/esm/scriptureforge/models/text-data';
import {
  BehaviorSubject,
  concatMap,
  debounceTime,
  distinctUntilChanged,
  filter,
  map,
  merge,
  mergeMap,
  Observable,
  of,
  groupBy as rxjsGroupBy,
  shareReplay,
  startWith,
  Subscription,
  switchMap,
  take
} from 'rxjs';
import { v4 as uuidv4 } from 'uuid';
import { ActivatedBookChapterService, RouteBookChapter } from 'xforge-common/activated-book-chapter.service';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { I18nService } from 'xforge-common/i18n.service';
import { quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { SFProjectProfileDoc } from '../../../../core/models/sf-project-profile-doc';
import { TextDocId } from '../../../../core/models/text-doc';
import { SFProjectService } from '../../../../core/sf-project.service';
import { notNull } from '../../../../../type-utils';
import { LynxCountToOffsetFunc } from './lynx-editor';
import { LynxInsight, LynxInsightAction } from './lynx-insight';
import { LynxWorkspaceFactory } from './lynx-workspace-factory.service';

/**
 * Time (ms) to wait for a doc's burst of diagnostics events to settle before processing the last one.
 *
 * The Lynx workspace re-emits the merged diagnostics of all providers (checkers) every time any one provider
 * reports.  A single doc change therefore produces one event per provider, each carrying only the diagnostics of
 * the providers that have reported so far, and only the last event of the burst is complete.  The providers
 * validate synchronously, so the whole burst arrives within one task and any non-negative delay lets it settle.
 */
const DIAGNOSTICS_SETTLE_TIME = 10;

/** A change to an open text doc, as handed to Lynx's document manager. */
type TextDocChange = { kind: 'ops'; changes: DocumentChanges<Op> } | { kind: 'recreated'; data: DocumentData<Delta> };

@Injectable({
  providedIn: 'root'
})
export class LynxWorkspaceService {
  private projectId?: string;
  private textDocId?: TextDocId;
  private currentBookChapter?: RouteBookChapter;
  private textDocChangeSubscription?: Subscription;
  private projectDocChangeSubscription?: Subscription;
  private readonly curInsightsByEventUriAndSource = new Map<string, Map<string, LynxInsight[]>>();
  private curInsightsFlattened: LynxInsight[] = [];
  private onTypeEditsSequence = 0;
  private onTypeEditsActiveDelta?: Delta;

  // Emits when workspace is recreated when project settings change
  private rawInsightSourceSubject$ = new BehaviorSubject<Observable<LynxInsight[]> | null>(null);

  // Switches to new insights streams when a new workspace is created
  public rawInsightSource$: Observable<LynxInsight[]> = this.rawInsightSourceSubject$.pipe(
    switchMap(source => source ?? of([]))
  );

  private lastLynxSettings?: LynxConfig;
  private workspace?: Workspace<Op>;

  /** Emits `true` while a new project's insights are loading, and `false` once the first insights arrive. */
  public readonly taskRunningStatus$: Observable<boolean>;

  constructor(
    private readonly projectService: SFProjectService,
    private readonly i18n: I18nService,
    private readonly activatedProjectService: ActivatedProjectService,
    private readonly activatedBookChapterService: ActivatedBookChapterService,
    private readonly destroyRef: DestroyRef,
    private readonly documentReader: TextDocReader,
    private readonly workspaceFactory: LynxWorkspaceFactory,
    @Inject(DocumentManager) private readonly documentManager: DocumentManager<ScriptureDeltaDocument, Op, Delta>
  ) {
    this.activatedProjectService.projectDoc$
      .pipe(quietTakeUntilDestroyed(this.destroyRef))
      .subscribe(projectDoc => this.onProjectActivated(projectDoc));
    this.activatedBookChapterService.activatedBookChapter$
      .pipe(quietTakeUntilDestroyed(this.destroyRef))
      .subscribe(bookChapter => this.onBookChapterActivated(bookChapter));

    // Task is running if new project activated and insights have not yet been emitted by rawInsightSource$
    this.taskRunningStatus$ = this.activatedProjectService.projectDoc$.pipe(
      switchMap(projectDoc => {
        if (projectDoc == null) {
          return of(false);
        }

        // Start with true (task running), then emit false when first insights are received
        return this.rawInsightSource$.pipe(
          take(1),
          map(() => false),
          startWith(true)
        );
      }),
      distinctUntilChanged(),
      shareReplay(1)
    );
  }

  get currentInsights(): LynxInsight[] {
    return this.curInsightsFlattened;
  }

  async init(): Promise<void> {
    // Locale change handler for when a workspace is eventually created
    this.i18n.locale$.pipe(quietTakeUntilDestroyed(this.destroyRef)).subscribe(async locale => {
      if (this.workspace) {
        await this.workspace.changeLanguage(locale.canonicalTag);
      }
    });
  }

  async getActions(insight: LynxInsight): Promise<LynxInsightAction[]> {
    const doc: ScriptureDeltaDocument | undefined = await this.documentManager.get(insight.textDocId.toString());
    if (doc == null || this.workspace == null) {
      return [];
    }
    let severity: DiagnosticSeverity = DiagnosticSeverity.Information;
    switch (insight.type) {
      case 'info':
        severity = DiagnosticSeverity.Information;
        break;
      case 'warning':
        severity = DiagnosticSeverity.Warning;
        break;
      case 'error':
        severity = DiagnosticSeverity.Error;
        break;
    }
    const diagnostic: Diagnostic = {
      code: insight.code,
      source: insight.source,
      range: {
        start: doc.positionAt(insight.range.index),
        end: doc.positionAt(insight.range.index + insight.range.length)
      },
      message: insight.description,
      severity,
      data: insight.data
    };
    const fixes = await this.workspace.getDiagnosticFixes(insight.textDocId.toString(), diagnostic);
    return fixes.map(fix => ({
      id: uuidv4(),
      insight,
      label: fix.title,
      isPrimary: fix.isPreferred,
      ops: fix.edits
    }));
  }

  async getOnTypeEdits(delta: Delta, embedCountsToOffset: LynxCountToOffsetFunc): Promise<Delta[]> {
    if (this.workspace == null) {
      return [];
    }

    const { autoCorrectionsEnabled } = this.getLynxSettings(this.activatedProjectService.projectDoc);

    // No edits if auto-corrections are not enabled
    if (!autoCorrectionsEnabled) {
      return [];
    }

    const curDocUri: string | undefined = this.textDocId?.toString();
    if (curDocUri == null) {
      return [];
    }

    // Increment sequence number for this call
    const currentSequence = ++this.onTypeEditsSequence;
    let isAborted = false;

    // Compose with any existing active delta
    this.onTypeEditsActiveDelta = this.onTypeEditsActiveDelta?.compose(delta) ?? delta;

    try {
      const ops: Op[] = this.onTypeEditsActiveDelta.ops;
      let offset: number = 0;
      let text: string = '';

      for (let i = 0; i < ops.length; i++) {
        if (typeof ops[i].insert === 'string') {
          text = ops[i].insert as string;
          break;
        } else if (typeof ops[i].retain === 'number') {
          offset += ops[i].retain as number;
          continue;
        } else {
          return [];
        }
      }

      const doc: ScriptureDeltaDocument | undefined = await this.documentManager.get(curDocUri);

      // 'offset' may be stale here. For example, a blank embed may have been auto-deleted while awaiting the doc.
      // Check if a newer call has superseded this one while we were awaiting the document.
      if (currentSequence !== this.onTypeEditsSequence) {
        isAborted = true;
        return []; // Abort - a newer call is handling this
      }

      if (doc == null) {
        return [];
      }

      const edits: Delta[] = [];
      for (const ch of this.workspace.getOnTypeTriggerCharacters()) {
        let startIndex: number = 0;
        while (startIndex < text.length) {
          const chIndex: number = text.indexOf(ch, startIndex);
          if (chIndex >= 0) {
            const adjustedOffset: number = offset + chIndex + 1 - embedCountsToOffset(offset);
            const position: Position = doc.positionAt(adjustedOffset);
            const chEdits: Op[] | undefined = await this.workspace.getOnTypeEdits(curDocUri, position, ch);

            // Check sequence number again after each async operation
            if (currentSequence !== this.onTypeEditsSequence) {
              isAborted = true;
              return []; // Abort - a newer call is handling this
            }

            if (chEdits != null && chEdits.length > 0) {
              edits.push(new Delta(chEdits));
            }
            startIndex = chIndex + ch.length;
          } else {
            break;
          }
        }
      }
      return edits;
    } finally {
      // Clear active delta if this call finished without aborting
      if (!isAborted) {
        this.onTypeEditsActiveDelta = undefined;
      }
    }
  }

  /**
   * Reconfigures the workspace with new settings and re-initializes it.
   */
  private async reconfigureWorkspace(lynxSettings: LynxConfig): Promise<void> {
    this.curInsightsByEventUriAndSource.clear();
    this.curInsightsFlattened = [];

    // Create a new workspace with the updated settings
    this.workspace = this.workspaceFactory.createWorkspace(this.documentManager, lynxSettings);

    // Workspace init causes localizer init.  Important that this is done before emitting the new insight source.
    await this.workspace.init();
    await this.workspace.changeLanguage(this.i18n.localeCode);

    const newInsightSource$ = this.workspace.diagnosticsChanged$.pipe(
      // Per event URI, wait for the burst of per-provider events to settle (see DIAGNOSTICS_SETTLE_TIME), then
      // process only the latest event, cancelling any processing still in flight for that URI.
      rxjsGroupBy(event => event.uri),
      mergeMap(group$ =>
        group$.pipe(
          debounceTime(DIAGNOSTICS_SETTLE_TIME),
          switchMap(event => this.onDiagnosticsChanged(event))
        )
      ),
      debounceTime(10) // Debouncing avoids emitting after each event URI when loading a new project
    );

    this.rawInsightSourceSubject$.next(newInsightSource$);
  }

  private async onDiagnosticsChanged(event: DiagnosticsChanged): Promise<LynxInsight[]> {
    if (event.diagnostics.length === 0) {
      this.curInsightsByEventUriAndSource.delete(event.uri);
    } else {
      const doc: ScriptureDeltaDocument | undefined = await this.documentManager.get(event.uri);

      if (!this.curInsightsByEventUriAndSource.has(event.uri)) {
        this.curInsightsByEventUriAndSource.set(event.uri, new Map<string, LynxInsight[]>());
      }

      if (doc != null) {
        const textDocIdParts: string[] = event.uri.split(':', 3);
        const textDocId = new TextDocId(
          textDocIdParts[0],
          Canon.bookIdToNumber(textDocIdParts[1]),
          parseInt(textDocIdParts[2])
        );

        // Group diagnostics by source so that an insight id can be reused if the diagnostic matches an
        // existing insight of the same source.
        const diagnosticsBySource = groupBy(event.diagnostics, 'source');

        // A provider that finds no issues is simply absent from the event; Lynx never reports an empty result for it.
        // Since the settled event is the complete report of every provider for this doc, the doc's insights are
        // rebuilt from the event alone, so a source that stops reporting (e.g. because applying an insight action
        // resolved its last diagnostic) loses its previous insights instead of keeping them (SF-3844, SF-3786,
        // SF-3914).
        const prevInsightsBySource: Map<string, LynxInsight[]> =
          this.curInsightsByEventUriAndSource.get(event.uri) ?? new Map<string, LynxInsight[]>();
        const updatedInsightsBySource = new Map<string, LynxInsight[]>();

        for (const [source, diagnosticsForSource] of Object.entries(diagnosticsBySource)) {
          const updatedInsightsForSource: LynxInsight[] = [];
          const currentInsightsForSource: LynxInsight[] = prevInsightsBySource.get(source) ?? [];

          for (const diagnostic of diagnosticsForSource) {
            let type: LynxInsightType = 'info';
            switch (diagnostic.severity) {
              case DiagnosticSeverity.Information:
              case DiagnosticSeverity.Hint:
                type = 'info';
                break;
              case DiagnosticSeverity.Warning:
                type = 'warning';
                break;
              case DiagnosticSeverity.Error:
                type = 'error';
                break;
            }

            const start: number = doc.offsetAt(diagnostic.range.start);
            const end: number = doc.offsetAt(diagnostic.range.end);
            const range = { index: start, length: end - start };

            // Look for matching existing insight
            const existingMatchingInsight: LynxInsight | undefined = currentInsightsForSource.find(curInsight => {
              return (
                curInsight.code === diagnostic.code.toString() &&
                curInsight.type === type &&
                curInsight.range.index === range.index &&
                curInsight.range.length === range.length
              );
            });

            updatedInsightsForSource.push({
              id: existingMatchingInsight?.id ?? uuidv4(), // Reuse id if matching insight found, otherwise generate
              type,
              textDocId,
              range: { index: start, length: end - start },
              code: diagnostic.code.toString(),
              source: diagnostic.source,
              description: diagnostic.message,
              moreInfo: diagnostic.moreInfo,
              data: diagnostic.data
            });
          }

          updatedInsightsBySource.set(source, updatedInsightsForSource);
        }

        this.curInsightsByEventUriAndSource.set(event.uri, updatedInsightsBySource);
      }
    }

    // Flatten the 2D map to a single array of insights
    const allInsights: LynxInsight[] = [];
    for (const uriMap of this.curInsightsByEventUriAndSource.values()) {
      for (const sourceInsights of uriMap.values()) {
        allInsights.push(...sourceInsights);
      }
    }

    this.curInsightsFlattened = allInsights;
    return allInsights;
  }

  private async onProjectActivated(projectDoc: SFProjectProfileDoc | undefined): Promise<void> {
    if (projectDoc?.id === this.projectId) {
      return;
    }

    this.curInsightsByEventUriAndSource.clear();
    this.curInsightsFlattened = [];

    if (this.projectDocChangeSubscription != null) {
      this.projectDocChangeSubscription.unsubscribe();
      this.projectDocChangeSubscription = undefined;
    }

    this.projectId = projectDoc?.id;
    this.documentReader.textDocIds = getTextDocIds(projectDoc);
    this.lastLynxSettings = this.getLynxSettings(projectDoc);

    await this.documentManager.reset();

    if (projectDoc != null) {
      // Configure workspace for the new project's settings
      await this.reconfigureWorkspace(this.lastLynxSettings);

      this.projectDocChangeSubscription = projectDoc.changes$
        .pipe(quietTakeUntilDestroyed(this.destroyRef))
        .subscribe(async () => {
          // The project's texts are compared rather than the ops examined, because the project's data can also change
          // without ops, by being recreated.
          const oldTextDocIds: Set<string> = this.documentReader.textDocIds;
          this.documentReader.textDocIds = getTextDocIds(projectDoc);
          // created texts
          for (const textDocId of setDifference(this.documentReader.textDocIds, oldTextDocIds)) {
            await this.documentManager.fireCreated(textDocId);
          }
          // deleted texts
          for (const textDocId of setDifference(oldTextDocIds, this.documentReader.textDocIds)) {
            await this.documentManager.fireDeleted(textDocId);
          }

          // Handle Lynx settings changes
          const currentLynxSettings: LynxConfig = this.getLynxSettings(projectDoc);
          const haveLynxSettingsChanged: boolean = this.lynxSettingsChanged(this.lastLynxSettings, currentLynxSettings);

          if (haveLynxSettingsChanged) {
            // Reconfigure workspace with new settings to enable/disable diagnostic providers
            await this.reconfigureWorkspace(currentLynxSettings);
          }

          this.lastLynxSettings = currentLynxSettings;

          // Re-evaluate whether documents should be opened/closed based on new settings
          if (haveLynxSettingsChanged) {
            await this.onBookChapterActivated(this.currentBookChapter);
          }
        });
    } else {
      // No project - clean up workspace if it exists
      this.workspace = undefined;
      this.rawInsightSourceSubject$.next(null);
      this.lastLynxSettings = undefined;
    }
  }

  private async onBookChapterActivated(bookChapter: RouteBookChapter | undefined): Promise<void> {
    this.currentBookChapter = bookChapter;

    const textDocId: TextDocId | undefined =
      this.activatedProjectService.projectId == null || bookChapter?.bookId == null || bookChapter.chapter == null
        ? undefined
        : new TextDocId(
            this.activatedProjectService.projectId,
            Canon.bookIdToNumber(bookChapter.bookId),
            bookChapter?.chapter
          );

    // 'textDocId' will be undefined if bookChapter has no chapter specified.
    // This can happen when navigating to a book that doesn't have a first chapter.
    if (textDocId == null) {
      return;
    }

    const { assessmentsEnabled, autoCorrectionsEnabled } = this.getLynxSettings(
      this.activatedProjectService.projectDoc
    );
    const shouldOpenDoc: boolean = assessmentsEnabled || autoCorrectionsEnabled;

    // If textDocId hasn't changed but we need to re-evaluate document state (e.g., settings changed)
    const isSameTextDoc = textDocId === this.textDocId;
    const isDocCurrentlyOpen = this.textDocId != null && this.textDocChangeSubscription != null;

    // Close document if it's open but no lynx feature is enabled or we are switching to a different document
    if (isDocCurrentlyOpen && (!shouldOpenDoc || !isSameTextDoc)) {
      await this.documentManager.fireClosed(this.textDocId!.toString());
      this.textDocChangeSubscription?.unsubscribe();
      this.textDocChangeSubscription = undefined;
      if (!isSameTextDoc) {
        this.textDocId = undefined;
      }
    }

    // Early return if same document and state doesn't need to change
    if (isSameTextDoc && isDocCurrentlyOpen === shouldOpenDoc) {
      return;
    }

    this.textDocId = textDocId;
    if (this.textDocId != null && shouldOpenDoc) {
      const uri: string = this.textDocId.toString();
      const textDoc = await this.projectService.getText(this.textDocId);

      // Do not notify Lynx if the document data does not yet exist
      if (textDoc.data == null) {
        this.textDocId = undefined;
        return;
      }

      await this.documentManager.fireOpened(uri, {
        format: 'scripture-delta',
        version: textDoc.adapter.version,
        content: textDoc.data as Delta
      });

      this.textDocChangeSubscription = merge(
        textDoc.ops$.pipe(
          map((changes: TextData): TextDocChange => ({
            kind: 'ops',
            changes: { contentChanges: changes.ops ?? [], version: textDoc.adapter.version }
          }))
        ),
        // The text doc data was recreated rather than changed by ops. The document manager is given the data as it is
        // now, rather than told to reload the data through the text doc reader. The reader would read the data later,
        // after awaiting the text doc, and by then the data could already hold ops applied after the recreation. Those
        // ops also come through ops$, so the document manager would apply them a second time.
        textDoc.create$.pipe(
          map((): TextData | undefined => textDoc.data),
          filter(notNull),
          map((data: TextData): TextDocChange => ({
            kind: 'recreated',
            data: { format: 'scripture-delta', version: textDoc.adapter.version, content: new Delta(data.ops) }
          }))
        )
      )
        .pipe(
          // The document manager gets one change at a time, in order, so that ops after a recreation apply to the
          // recreated data.
          concatMap((change: TextDocChange) =>
            change.kind === 'ops'
              ? this.documentManager.fireChanged(uri, change.changes)
              : // A document that is open already, given data again, takes the data as its content.
                this.documentManager.fireOpened(uri, change.data)
          ),
          quietTakeUntilDestroyed(this.destroyRef)
        )
        .subscribe();
    }
  }

  /**
   * Extracts the Lynx configuration settings from a project profile document.
   * @param projectDoc The project profile document to extract settings from
   * @returns The Lynx configuration with default values of false if not set
   */
  private getLynxSettings(projectDoc: SFProjectProfileDoc | undefined): LynxConfig {
    return {
      autoCorrectionsEnabled: projectDoc?.data?.lynxConfig?.autoCorrectionsEnabled ?? false,
      assessmentsEnabled: projectDoc?.data?.lynxConfig?.assessmentsEnabled ?? false,
      punctuationCheckerEnabled: projectDoc?.data?.lynxConfig?.punctuationCheckerEnabled ?? false,
      allowedCharacterCheckerEnabled: projectDoc?.data?.lynxConfig?.allowedCharacterCheckerEnabled ?? false
    };
  }

  /**
   * Compares two Lynx configuration objects to determine if any settings have changed.
   * @param prev The previous Lynx configuration
   * @param curr The current Lynx configuration
   * @returns true if any settings have changed, false if settings are the same
   */
  private lynxSettingsChanged(prev: LynxConfig | undefined, curr: LynxConfig): boolean {
    if (prev == null) {
      return (
        curr.autoCorrectionsEnabled ||
        curr.assessmentsEnabled ||
        curr.punctuationCheckerEnabled ||
        curr.allowedCharacterCheckerEnabled
      );
    }

    return (
      curr.autoCorrectionsEnabled !== prev.autoCorrectionsEnabled ||
      curr.assessmentsEnabled !== prev.assessmentsEnabled ||
      curr.punctuationCheckerEnabled !== prev.punctuationCheckerEnabled ||
      curr.allowedCharacterCheckerEnabled !== prev.allowedCharacterCheckerEnabled
    );
  }
}

@Injectable({
  providedIn: 'root'
})
export class TextDocReader implements DocumentReader<Delta> {
  public textDocIds: Set<string> = new Set();

  constructor(private readonly projectService: SFProjectService) {}

  keys(): Promise<string[]> {
    return Promise.resolve([...this.textDocIds]);
  }

  async read(uri: string): Promise<DocumentData<Delta> | undefined> {
    const textDoc = await this.projectService.getText(uri);
    if (textDoc.data == null) return undefined;
    return {
      format: 'scripture-delta',
      content: textDoc.data as Delta,
      version: textDoc.adapter.version
    };
  }
}

function getTextDocIds(projectDoc: SFProjectProfileDoc | undefined): Set<string> {
  if (projectDoc == null || projectDoc.data == null) {
    return new Set<string>();
  }
  return new Set<string>(
    projectDoc.data.texts.flatMap(text =>
      text.chapters.map(chapter => getTextDocId(projectDoc.id, text.bookNum, chapter.number))
    )
  );
}

function* setDifference(x: Set<string>, y: Set<string>): Iterable<string> {
  for (const value of x) {
    if (!y.has(value)) {
      yield value;
    }
  }
}
