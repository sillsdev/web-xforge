import { InjectionToken } from '@angular/core';
import { DraftingEngine, ProjectScriptureRange } from 'realtime-server/lib/esm/scriptureforge/models/translate-config';
import { BuildDto } from '../../machine-api/build-dto';
import { BuildStates } from '../../machine-api/build-states';

/**
 * The build configuration for a pre-translation build.
 */
export interface BuildConfig {
  projectId: string;
  trainingDataFiles: string[];
  /**
   * The DataIds of all training data files offered to the user for this build, of which `trainingDataFiles` is the
   * selected subset. Persisted so a later build can tell newly added files from deliberately deselected ones. Omit
   * if the available set is not being reported.
   */
  availableTrainingDataFiles?: string[];
  trainingScriptureRanges: ProjectScriptureRange[];
  translationScriptureRanges: ProjectScriptureRange[];
  sendEmailOnBuildFinished: boolean;
  draftingEngine?: DraftingEngine;
  /** A developer option to train with few steps, which is quick but inaccurate. Ignored by engines that do not train. */
  fastTraining?: boolean;
  /** A developer option to use a cheaper LLM than Serval would choose. Ignored by engines that do not use an LLM. */
  useCheaperLlm?: boolean;
}

/** The outcome of a request to start a draft build. */
export interface StartBuildResult {
  /**
   * Whether a build that was already active was joined, rather than a new build started. When true, the
   * configuration submitted with the request was not used.
   */
  joinedExistingBuild: boolean;
  /** The state and progress of the build, as with DraftGenerationService.pollBuildProgress(). */
  job?: BuildDto;
}

/**
 * Configuration options for DraftGenerationService.
 */
export interface DraftGenerationServiceOptions {
  /**
   * Polling frequency in milliseconds.
   */
  pollRate: number;
}

/**
 * Configuration options for DraftGenerationService.
 */
export const DRAFT_GENERATION_SERVICE_OPTIONS = new InjectionToken<DraftGenerationServiceOptions>(
  'DRAFT_GENERATION_SERVICE_OPTIONS',
  {
    providedIn: 'root',
    factory: () => ({
      pollRate: 10_000 // Default to 10 seconds
    })
  }
);

/**
 * Build states for builds that are under way.  A new build should not be started if current build
 * is in one of these states.
 */
export const activeBuildStates: BuildStates[] = [
  BuildStates.Active,
  BuildStates.Pending,
  BuildStates.Queued,
  BuildStates.Finishing
];
