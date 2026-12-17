import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { createRootRoute, createRoute, createRouter, RouterProvider } from "@tanstack/react-router"
import { createRoot } from "react-dom/client"
import { App, viewOf } from "./App"
import { RawPage, rawViewOf } from "./raw/page"
import "./styles.css"

// Results only change when the CLI is asked again: the dev server caches them until "刷新".
const queries = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false, refetchOnWindowFocus: false } } })

const root = createRootRoute()
const index = createRoute({ getParentRoute: () => root, path: "/", validateSearch: viewOf, component: App })
const raw = createRoute({ getParentRoute: () => root, path: "/raw", validateSearch: rawViewOf, component: RawPage })
const router = createRouter({ routeTree: root.addChildren([index, raw]) })

declare module "@tanstack/react-router" {
  interface Register {
    router: typeof router
  }
}

createRoot(document.getElementById("root")!).render(
  <QueryClientProvider client={queries}>
    <RouterProvider router={router} />
  </QueryClientProvider>,
)
