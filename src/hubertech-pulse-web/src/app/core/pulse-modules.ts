/** Client-side registry of the feature module routes hosted by the shell. */
export interface PulseModule {
  readonly key: string;
  readonly label: string;
  readonly path: string;
  readonly description: string;
}

export const PULSE_MODULES: readonly PulseModule[] = [
  {
    key: 'autodesk',
    label: 'Autodesk',
    path: '/autodesk',
    description: 'Autodesk project and model insights.',
  },
  {
    key: 'recipes',
    label: 'Recipes',
    path: '/recipes',
    description: 'Deep Recipes: ad-free recipes ranked by anti-SEO score.',
  },
  {
    key: 'rf',
    label: 'RF Bench',
    path: '/rf',
    description: 'RTL-SDR V3 frequency checks, Maidenhead distances, band plans and a capture logbook, all offline.',
  },
];
