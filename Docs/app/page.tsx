// Each tab is a root folder, so the site root has no page of its own. A static host cannot redirect.
export default function Home() {
  return <meta httpEquiv="refresh" content="0;url=/overview/" />;
}
