import type { Metadata } from 'next';
import { RootProvider } from 'fumadocs-ui/provider/next';
import { i18nProvider } from 'fumadocs-ui/i18n';
import { SiteFavicon } from '@/components/site-icon';
import { StaticSearchDialog } from '@/components/search';
import { translations } from '@/lib/translations';
import './global.css';

export const metadata: Metadata = {
  title: { default: 'Orisumi', template: '%s | Orisumi' },
  description: 'Orisumi 项目文档。',
};

export default function Layout({ children }: LayoutProps<'/'>) {
  return (
    <html lang="zh-CN" suppressHydrationWarning>
      <body className="flex min-h-screen flex-col">
        <SiteFavicon />
        <RootProvider i18n={i18nProvider(translations)} search={{ SearchDialog: StaticSearchDialog }}>
          {children}
        </RootProvider>
      </body>
    </html>
  );
}
