import { source } from '@/lib/source';
import { createFromSource } from 'fumadocs-core/search/server';

// The site is static: this is the whole index, and the browser searches it.
export const revalidate = false;

export const { staticGET: GET } = createFromSource(source);
