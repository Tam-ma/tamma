import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { CostEstimateWidget } from './CostEstimateWidget';

const { mockApi, roster } = vi.hoisted(() => ({
  mockApi: { estimate: vi.fn() },
  roster: vi.fn(),
}));

vi.mock('../../api/provider-models', () => ({ providerModelsApi: { listProviderModelSettings: roster } }));

const row = (provider: string, model: string | null, hasOverride = false) => ({ provider, model, hasOverride });

async function estimateNow(): Promise<void> {
  const button = screen.getByRole('button', { name: 'Estimate' });
  await waitFor(() => expect(button).toBeEnabled());
  fireEvent.click(button);
}

vi.mock('../../api/pricing', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/pricing')>();
  return { ...actual, tenantPricingApi: mockApi };
});

describe('CostEstimateWidget', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    roster.mockResolvedValue({ providers: [row('anthropic', 'model-a')] });
  });

  it("starts with the model from the organization's settings, its own choice first", async () => {
    roster.mockResolvedValue({ providers: [row('none', null), row('anthropic', 'model-a'), row('openai', 'model-b', true)] });
    render(<CostEstimateWidget />);
    await waitFor(() => expect(screen.getByLabelText('Provider')).toHaveValue('openai'));
    expect(screen.getByLabelText('Model')).toHaveValue('model-b');
  });

  it('names no model when the settings cannot be read, and asks for one', async () => {
    roster.mockRejectedValue(new Error('403'));
    render(<CostEstimateWidget />);
    await waitFor(() => expect(roster).toHaveBeenCalled());
    expect(screen.getByLabelText('Model')).toHaveValue('');
    expect(screen.getByRole('button', { name: 'Estimate' })).toBeDisabled();
  });

  it('keeps what the person typed before the settings arrived', async () => {
    let arrive: (v: unknown) => void = () => undefined;
    roster.mockReturnValue(new Promise((resolve) => (arrive = resolve)));
    render(<CostEstimateWidget />);
    fireEvent.change(screen.getByLabelText('Model'), { target: { value: 'typed' } });
    arrive({ providers: [row('openai', 'model-b')] });
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.getByLabelText('Model')).toHaveValue('typed');
    expect(screen.getByLabelText('Provider')).toHaveValue('');
  });

  it('renders the sell price + pricing mode and NEVER a cost/margin figure', async () => {
    mockApi.estimate.mockResolvedValueOnce({
      provider: 'anthropic',
      model: 'model-a',
      inputTokens: 1000,
      outputTokens: 1000,
      pricingMode: 'platform_provided',
      sellPriceUsd: 0.0123,
      invoice: { sellPriceUsd: 0.01 },
    });

    render(<CostEstimateWidget />);
    await estimateNow();

    await waitFor(() => expect(screen.getByText('$0.012300')).toBeInTheDocument());
    expect(screen.getByText('Provided by Tamma')).toBeInTheDocument();
    // Security: the tenant surface must never render platform cost/margin.
    expect(screen.queryByText(/margin/i)).toBeNull();
    expect(screen.queryByText(/cost basis/i)).toBeNull();
    expect(screen.queryByText(/costBasis/i)).toBeNull();
  });

  it('shows zero markup for BYOK mode', async () => {
    mockApi.estimate.mockResolvedValueOnce({
      provider: 'anthropic',
      model: 'x',
      inputTokens: 1,
      outputTokens: 1,
      pricingMode: 'byok',
      sellPriceUsd: 0,
      invoice: { sellPriceUsd: 0 },
    });

    render(<CostEstimateWidget />);
    await estimateNow();

    await waitFor(() => expect(screen.getByText('Your own key')).toBeInTheDocument());
    expect(screen.getByText('$0.000000')).toBeInTheDocument();
  });

  it('surfaces an unknown-model server error inline (never a silent $0)', async () => {
    const { ApiError } = await import('../../api/client');
    mockApi.estimate.mockRejectedValueOnce(
      new ApiError(400, 'API error', {
        error: 'PRICING.UNKNOWN_MODEL',
        message: 'No price sheet for provider/model.',
      }),
    );

    render(<CostEstimateWidget />);
    await estimateNow();

    await waitFor(() =>
      expect(screen.getByText(/No price sheet for provider\/model/i)).toBeInTheDocument(),
    );
    // No result row rendered on error (the "Model access" label only appears on success).
    expect(screen.queryByText('Model access')).toBeNull();
  });
});
