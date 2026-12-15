import { ProjectScriptureRange } from 'realtime-server/lib/esm/scriptureforge/models/translate-config';
import { BuildStates } from './build-states';
import { ResourceDto } from './resource-dto';

export interface BuildDto extends ResourceDto {
  revision: number;
  engine: ResourceDto;
  percentCompleted: number;
  message: string;
  state: BuildStates;
  queueDepth: number;
  additionalInfo?: ServalBuildAdditionalInfo;
  /** The Serval deployment version that executed this build. */
  deploymentVersion?: string;
  /** Execution data from the Serval build, including training/pretranslation counts and language tags. */
  executionData?: BuildExecutionData;
}

// Enum Definition
export enum ServalDiagnosticSeverity {
  Info = 0,
  Warn = 1,
  Error = 2
}

/**
 * Not a comprehensive list of the build diagnostics, but the ones which we can correctly handle
 */
export enum ServalDiagnosticCode {
  TooFewSegmentsSelectedForTraining = 'CONFIG-0003',
  LowConfidence = 'MODEL-0003'
}

// Model Interface
export interface ServalBuildDiagnostic {
  code: string;
  category: string;
  message: string;
  severity: ServalDiagnosticSeverity;
  data: Record<string, any>;
}

/** Execution data from a Serval translation build. */
export interface BuildExecutionData {
  averagePretranslationConfidence?: number;
  diagnostics: ServalBuildDiagnostic[];
  diagnosticsTruncated?: boolean;
  isPretranslateFilteredByChapter?: boolean;
  isTrainFilteredByChapter?: boolean;
  pretranslateCount: number;
  resolvedSourceLanguage?: string;
  resolvedTargetLanguage?: string;
  sourceLanguageTag?: string;
  targetLanguageTag?: string;
  trainCount: number;
  usage?: ServalBuildUsage;
}

/** Additional information about a Serval build. */
export interface ServalBuildAdditionalInfo {
  buildId: string;
  corporaIds?: string[];
  dateFinished?: string;
  dateGenerated?: string;
  dateRequested?: string;
  parallelCorporaIds?: string[];
  step: number;
  trainingScriptureRanges: ProjectScriptureRange[];
  translationEngineId: string;
  translationScriptureRanges: ProjectScriptureRange[];
  trainingDataFileIds: string[];
  requestedByUserId?: string;
  canDenormalizeQuotes: boolean;
  translationEngineType?: string;
  /** Whether the build was made with the fast training developer option. */
  fastTraining?: boolean;
  /** Whether the build was made with the cheaper LLM developer option. */
  useCheaperLlm?: boolean;
}

/** Cost and token usage information for a Serval build. */
export interface ServalBuildUsage {
  totalCostCredits: number;
  totalInputTokens: number;
  totalOutputTokens: number;
}
