import { createMDX } from 'fumadocs-mdx/next';

const withMDX = createMDX();

/** @type {import('next').NextConfig} */
const config = {
  reactStrictMode: true,
  agentRules: false,
  output: 'export',
  // GitHub Pages serves folders, and a tab like /overview has pages below it.
  trailingSlash: true,
  images: { unoptimized: true },
};

export default withMDX(config);
