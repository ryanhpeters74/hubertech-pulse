import { Routes } from '@angular/router';
import { PULSE_MODULES } from './core/pulse-modules';

const IMPLEMENTED = new Set(['autodesk', 'recipes', 'rf']);

export const routes: Routes = [
  {
    path: '',
    pathMatch: 'full',
    title: 'Overview',
    loadComponent: () => import('./pages/overview/overview-page').then((m) => m.OverviewPage),
  },
  {
    path: 'autodesk',
    title: 'Autodesk',
    loadComponent: () => import('./features/autodesk/autodesk-page').then((m) => m.AutodeskPage),
  },
  {
    path: 'recipes',
    title: 'Recipes',
    loadComponent: () => import('./features/recipes/recipes-page').then((m) => m.RecipesPage),
  },
  {
    // Deep link into cook mode (used by command-palette search results).
    path: 'recipes/:id',
    title: 'Recipe',
    loadComponent: () => import('./features/recipes/recipes-page').then((m) => m.RecipesPage),
  },
  {
    path: 'rf',
    title: 'RF Bench',
    loadComponent: () => import('./features/rf/rf-page').then((m) => m.RfPage),
  },
  // Modules without a feature implementation yet use the generic route host.
  ...PULSE_MODULES.filter((module) => !IMPLEMENTED.has(module.key)).map((module) => ({
    path: module.path.slice(1),
    title: module.label,
    data: { module },
    loadComponent: () => import('./pages/module-host/module-host-page').then((m) => m.ModuleHostPage),
  })),
  {
    path: '**',
    title: 'Page not found',
    loadComponent: () => import('./pages/not-found/not-found-page').then((m) => m.NotFoundPage),
  },
];
