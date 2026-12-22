/**
 * Base Embedding Provider
 *
 * Abstract base class for embedding providers with common functionality.
 */

import type { IEmbeddingProvider, EmbeddingProviderConfig } from '../types.js';
import { EmbeddingError, EmbeddingNotInitializedError } from '../errors.js';
import { errorCode } from '../../error-code.js';

/**
 * Abstract base class for embedding providers
 */
export abstract class BaseEmbeddingProvider implements IEmbeddingProvider {
  abstract readonly name: string;
  abstract readonly dimensions: number;
  abstract readonly maxBatchSize: number;

  protected initialized = false;
  protected config: EmbeddingProviderConfig | null = null;

  /**
   * Initialize the provider
   */
  abstract initialize(config: EmbeddingProviderConfig): Promise<void>;

  /**
   * Generate embedding for a single text
   */
  abstract embed(text: string): Promise<number[]>;

  /**
   * Batch embed multiple texts
   */
  abstract embedBatch(texts: string[]): Promise<number[][]>;

  /**
   * Get estimated cost for embedding
   */
  abstract estimateCost(tokenCount: number): number;

  /**
   * Dispose resources
   */
  async dispose(): Promise<void> {
    this.initialized = false;
    this.config = null;
  }

  /**
   * Check if provider is initialized
   */
  protected ensureInitialized(): void {
    if (!this.initialized) {
      throw new EmbeddingNotInitializedError(this.name);
    }
  }

  /**
   * Validate embedding dimensions
   */
  protected validateEmbedding(embedding: number[]): void {
    if (embedding.length !== this.dimensions) {
      throw new EmbeddingError(
        `Invalid embedding dimensions: expected ${this.dimensions}, got ${embedding.length}`,
        { context: { expected: this.dimensions, actual: embedding.length } },
      );
    }
  }

  /**
   * Why a call failed, for an error message. The original message is not copied: a JSON parse
   * error quotes the answer, and a refused header quotes the API key.
   */
  protected failureText(error: unknown): string {
    if (error instanceof SyntaxError) return 'the answer was not valid JSON';
    const code = errorCode(error);
    return code === undefined ? 'no answer' : `no answer (${code})`;
  }

  /** What an HTTP status usually means here. The answer's own text can repeat what was sent. */
  protected statusText(status: number): string {
    if (status === 400) return 'HTTP 400. The input may be too long, or the model setting wrong';
    if (status === 401 || status === 403) return `HTTP ${status}. The API key was refused`;
    return `HTTP ${status}`;
  }

  /** Frees the connection of an answer nobody reads. */
  protected async discard(response: Response): Promise<void> {
    try {
      await response.body?.cancel();
    } catch {
      // The status is what counts.
    }
  }

  /**
   * Sleep for a specified duration (for rate limiting)
   */
  protected async sleep(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms));
  }
}
