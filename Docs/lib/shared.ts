import { createGetUrl } from 'fumadocs-core/source';

export const appName = 'Orisumi';
export const docsRoute = '/';
export const docsContentRoute = '/llms.mdx';
export const repositoryUrl = 'https://github.com/shenxianovo/Orisumi';

const getContentUrl = createGetUrl(docsContentRoute);

export function getPageMarkdownUrl(page: { slugs: string[]; locale?: string }) {
  const segments = [...page.slugs, 'content.md'];
  return { segments, url: getContentUrl(segments, page.locale) };
}
