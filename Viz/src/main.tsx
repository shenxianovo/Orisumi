import "@fontsource-variable/archivo/wdth.css"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { createRootRoute, createRoute, createRouter, lazyRouteComponent, RouterProvider } from "@tanstack/react-router"
import { createRoot } from "react-dom/client"
import { placeOf } from "./place"
import { RawPage, rawViewOf } from "./raw/page"
import "./styles.css"

const queries = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false, refetchOnWindowFocus: false } } })

const root = createRootRoute()
const world = createRoute({ getParentRoute: () => root, path: "/", validateSearch: placeOf, component: lazyRouteComponent(() => import("./home"), "Home") }) // with all that draws in three dimensions
const raw = createRoute({ getParentRoute: () => root, path: "/raw", validateSearch: rawViewOf, component: RawPage })
const router = createRouter({
  routeTree: root.addChildren([world, raw]),
  // Between the scene and the raw pages the one that is left dissolves. Within each of them, things move on their own.
  defaultViewTransition: { types: ({ fromLocation, pathChanged }) => (fromLocation && pathChanged && !document.hidden && !matchMedia("(prefers-reduced-motion: reduce)").matches ? ["page"] : false) },
})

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
