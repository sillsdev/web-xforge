import { WritingSystem } from '../../common/models/writing-system';

export enum ProjectType {
  Standard = 'Standard',
  Resource = 'Resource',
  BackTranslation = 'BackTranslation',
  Daughter = 'Daughter',
  Transliteration = 'Transliteration',
  TransliterationManual = 'TransliterationManual',
  TransliterationWithEncoder = 'TransliterationWithEncoder',
  StudyBible = 'StudyBible',
  ConsultantNotes = 'ConsultantNotes',
  GlobalConsultantNotes = 'GlobalConsultantNotes',
  GlobalAnthropologyNotes = 'GlobalAnthropologyNotes',
  StudyBibleAdditions = 'StudyBibleAdditions',
  Auxiliary = 'Auxiliary',
  AuxiliaryResource = 'AuxiliaryResource',
  MarbleResource = 'MarbleResource',
  Xml = 'Xml',
  XmlResource = 'XmlResource',
  XmlDictionary = 'XmlDictionary',
  SourceLanguage = 'SourceLanguage',
  Dictionary = 'Dictionary',
  EnhancedResource = 'EnhancedResource'
}

export enum TranslateShareLevel {
  Anyone = 'anyone',
  Specific = 'specific'
}

export enum ParagraphBreakFormat {
  BestGuess = 'best_guess',
  Remove = 'remove',
  MoveToEnd = 'move_to_end'
}

export enum QuoteFormat {
  Denormalized = 'denormalized',
  Normalized = 'normalized'
}

export interface BaseProject {
  paratextId: string;
  shortName: string;
}

/**
 * A per-project scripture range.
 */
export interface ProjectScriptureRange {
  projectId: string;
  scriptureRange: string;
}

export interface DraftUsfmConfig {
  paragraphFormat: ParagraphBreakFormat;
  quoteFormat: QuoteFormat;
}

export enum DraftingEngine {
  Echo = 'Echo',
  Llm = 'Llm',
  Nmt = 'Nmt',
  /**
   * Sent by clients from before fast training could be combined with an engine. The server reads it as Nmt with fast
   * training.
   */
  NmtWithFastTraining = 'NmtWithFastTraining',
  NmtWithLlmPostProcessing = 'NmtWithLlmPostProcessing'
}

export interface DraftConfig {
  draftingSources: TranslateSource[];
  trainingSources: TranslateSource[];
  lastSelectedTrainingDataFiles: string[];
  /** Training data files available at the last build, to distinguish newly added files from deliberately deselected ones. */
  lastAvailableTrainingDataFiles?: string[];
  lastSelectedTrainingScriptureRanges?: ProjectScriptureRange[];
  lastSelectedTranslationScriptureRanges?: ProjectScriptureRange[];
  fastTraining?: boolean;
  useEcho?: boolean;
  useCheaperLlm?: boolean;
  servalConfig?: string;
  usfmConfig?: DraftUsfmConfig;
  sendEmailOnBuildFinished?: boolean;
  currentScriptureRange?: string;
  draftedScriptureRange?: string;
  draftInProgress?: boolean;
  lastDraftSuccessful?: boolean;
  availableDraftingEngines?: DraftingEngine[];
  draftingEngine?: DraftingEngine;
}

export interface TranslateConfig {
  translationSuggestionsEnabled?: boolean;
  source?: TranslateSource;
  defaultNoteTagId?: number;
  preTranslate: boolean;
  draftConfig: DraftConfig;
  projectType?: ProjectType;
  baseProject?: BaseProject;
}

export interface TranslateSource {
  paratextId: string;
  projectRef: string;
  name: string;
  shortName: string;
  writingSystem: WritingSystem;
  isRightToLeft?: boolean;
}
