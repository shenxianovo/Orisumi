import { readFileSync } from 'node:fs';
import { createOpenAI } from '@ai-sdk/openai';
import { defineConfig } from '@fumadocs/factory';
import { loadEnv } from 'vite';
import { source } from './lib/source';

const { OPENAI_API_KEY_FILE: keyFile } = loadEnv('factory', process.cwd(), 'OPENAI_API_KEY_FILE');
const openai = createOpenAI({
  baseURL: 'https://api.openai.com/v1',
  apiKey: keyFile ? () => JSON.parse(readFileSync(keyFile, 'utf8')).OPENAI_API_KEY : undefined,
});

export default defineConfig({
  source,
  model: openai.responses('gpt-6.3-astra'),
  agent: (settings) => ({
    ...settings,
    reasoning: 'high',
    providerOptions: { openai: { store: false } },
  }),
  include: ['Docs/content/docs'],
  checks: ['npm run types:check', 'orisumi-dev check DocsContent'],
});
