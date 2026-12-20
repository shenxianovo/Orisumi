import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { createRootRoute, createRoute, createRouter, RouterProvider } from "@tanstack/react-router"
import { createRoot } from "react-dom/client"
import { App, viewOf } from "./App"
import { DayPage } from "./day-page"
import { ProjectsPage } from "./projects-page"
import { RawPage, rawViewOf } from "./raw/page"
import { RhythmPage } from "./rhythm-page"
import "./styles.css"

// Results only change when the CLI is asked again: the dev server caches them until "刷新".
const queries = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false, refetchOnWindowFocus: false } } })

const root = createRootRoute()
const reading = createRoute({ getParentRoute: () => root, id: "read", validateSearch: viewOf, component: App })
const day = createRoute({ getParentRoute: () => reading, path: "/", component: DayPage })
const projects = createRoute({ getParentRoute: () => reading, path: "/projects", component: ProjectsPage })
const rhythm = createRoute({ getParentRoute: () => reading, path: "/rhythm", component: RhythmPage })
const raw = createRoute({ getParentRoute: () => root, path: "/raw", validateSearch: rawViewOf, component: RawPage })
const router = createRouter({ routeTree: root.addChildren([reading.addChildren([day, projects, rhythm]), raw]) })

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
