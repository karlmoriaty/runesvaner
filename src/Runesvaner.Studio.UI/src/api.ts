import { createApi, fetchBaseQuery } from '@reduxjs/toolkit/query/react';

export type Health = {
  status: string;
  version: string;
  dataPath: string;
  // Comma-separated RunesvanerQueryCapabilities flags reported by /api/health; absent on older servers.
  capabilities?: string;
};

export type CostRow = {
  provider: string;
  model: string;
  requests: number;
  priced: number;
  partial: number;
  unknown: number;
  total: number;
};

export type RequestRow = {
  requestId: string;
  parentRequestId?: string | null;
  sessionId: string | null;
  operation: string;
  provider: string | null;
  model: string;
  startedAtUtc: string;
  durationUs: number;
  ttftUs: number | null;
  status: string;
  application: string | null;
  environment: string | null;
  tenantHash: string | null;
  traceId: string | null;
  attempt: number;
  possibleDuplicateBilling: boolean;
  cost: number | null;
  costStatus: string;
};

export type SessionRow = {
  sessionId: string;
  startedAtUtc: string;
  endedAtUtc: string;
  requests: number;
  priced: number;
  partial: number;
  unknown: number;
  totalCost: number;
  models: string[];
  providers: string[];
};

export type RequestQuery = {
  limit?: number;
  session?: string | null;
  status?: string;
  model?: string;
  from?: string;
  to?: string;
};

export type ModalUsage = {
  imageTokens: number | null;
  imageCount: number | null;
  audioTokens: number | null;
  audioSeconds: number | null;
  characters: number | null;
  imageUnit: string;
  audioUnit: string;
};

export type ModalCost = {
  image: number | null;
  audio: number | null;
  characters: number | null;
};

export type Usage = {
  inputTokens: number | null;
  outputTokens: number | null;
  cachedInputTokens: number | null;
  reasoningTokens: number | null;
  source: string;
  // Absent on records written before multimodal usage existed.
  modal?: ModalUsage;
};

export type Segment = {
  kind: string;
  startOffsetUs: number;
  durationUs: number;
  estimated: boolean;
  measurement: string;
  lane: number;
};

export type CostBreakdown = {
  currency: string;
  input: number | null;
  cachedInput: number | null;
  output: number | null;
  reasoning: number | null;
  total: number | null;
  status: string;
  priceTableVersion: string;
  priceEntryId: string | null;
  modal?: ModalCost | null;
};

export type StreamStats = {
  ttftUs: number | null;
  ttfbUs: number | null;
  chunkCount: number;
  itlP50Us: number | null;
  itlP95Us: number | null;
  itlEstimated: boolean;
  tokensPerSecond: number | null;
  cancelled: boolean;
  interrupted: boolean;
  finishReason: string | null;
};

export type ContentCapture = {
  promptLength: number;
  promptHash: string | null;
  prompt: string | null;
  responseLength: number;
  responseHash: string | null;
  response: string | null;
  redactorVersion?: string | null;
  promptTruncated?: boolean;
  responseTruncated?: boolean;
};

export type RequestDetail = {
  requestId: string;
  parentRequestId?: string | null;
  operation: string;
  provider: string | null;
  requestModel: string | null;
  responseModel: string | null;
  startedAtUtc: string;
  durationUs: number;
  ttftUs: number | null;
  status: string;
  attempt: number;
  possibleDuplicateBilling: boolean;
  usage: Usage | null;
  segments: Segment[];
  tags: Record<string, string> | null;
  cost: CostBreakdown | null;
  stream: StreamStats | null;
  content?: ContentCapture | null;
};

export type ChildSegment = {
  kind: string;
  startOffsetUs: number;
  durationUs: number;
};

export type ChildRow = {
  requestId: string;
  operation: string;
  provider: string | null;
  model: string;
  startedAtUtc: string;
  durationUs: number;
  status: string;
  segments: ChildSegment[];
};

export const studioApi = createApi({
  reducerPath: 'studioApi',
  baseQuery: fetchBaseQuery({
    baseUrl: '/',
    prepareHeaders: (headers) => {
      const token = sessionStorage.getItem('runesvaner-token');
      if (token) {
        headers.set('authorization', `Bearer ${token}`);
      }
      return headers;
    }
  }),
  endpoints: (builder) => ({
    getHealth: builder.query<Health, void>({
      query: () => 'api/health'
    }),
    getCosts: builder.query<CostRow[], void>({
      query: () => 'api/costs'
    }),
    getRequests: builder.query<RequestRow[], RequestQuery | void>({
      query: (args) => {
        const params = new URLSearchParams({ limit: String(args?.limit ?? 20) });

        if (args?.session) {
          params.set('session', args.session);
        }

        if (args?.status) {
          params.set('status', args.status);
        }

        if (args?.model) {
          params.set('model', args.model);
        }

        if (args?.from) {
          params.set('from', args.from);
        }

        if (args?.to) {
          params.set('to', args.to);
        }

        return `api/requests?${params.toString()}`;
      }
    }),
    getSessions: builder.query<SessionRow[], void>({
      query: () => 'api/sessions'
    }),
    getRequest: builder.query<RequestDetail, string>({
      query: (requestId) => `api/requests/${encodeURIComponent(requestId)}`
    }),
    getChildren: builder.query<ChildRow[], string>({
      query: (requestId) => `api/requests/${encodeURIComponent(requestId)}/children`
    })
  })
});

export const {
  useGetHealthQuery,
  useGetCostsQuery,
  useGetRequestsQuery,
  useGetRequestQuery,
  useGetChildrenQuery,
  useGetSessionsQuery
} = studioApi;