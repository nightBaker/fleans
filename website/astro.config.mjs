import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

// https://astro.build/config
export default defineConfig({
  site: 'https://nightBaker.github.io',
  base: '/fleans',
  integrations: [
    starlight({
      title: 'Fleans',
      description: 'BPMN Workflow Engine on Orleans — Camunda on .NET Orleans',
      logo: {
        src: './src/assets/logo.svg',
        replacesTitle: false,
      },
      favicon: '/favicon.svg',
      head: [
        // Archify diagrams (public/diagrams/*.html) are embedded as iframes with
        // `data-arch-src`; keep their `?theme=` in sync with Starlight's theme toggle.
        {
          tag: 'script',
          content: `(() => {
  const sync = () => {
    const theme = document.documentElement.dataset.theme === 'light' ? 'light' : 'dark';
    document.querySelectorAll('iframe[data-arch-src]').forEach((f) => {
      const src = f.dataset.archSrc + '?embed=1&theme=' + theme;
      if (f.getAttribute('src') !== src) f.setAttribute('src', src);
    });
  };
  // Re-skin the diagram canvas with the site's neutrals (same-origin iframe), so
  // regenerated Archify files need no hand edits. Node colors stay Archify's.
  const SKIN = 'html[data-embed="true"][data-theme="dark"]{--bg:#1b1818;--grid:#272323;--mask:#221f1f;--panel:rgba(34,31,31,.96)}'
    + 'html[data-embed="true"][data-theme="light"]{--bg:#fff;--grid:#f1efef;--mask:#f7f6f6;--panel:rgba(247,246,246,.97)}';
  const skin = (f) => {
    try {
      const d = f.contentDocument;
      if (d && d.head && !d.getElementById('fl-skin')) {
        const s = d.createElement('style');
        s.id = 'fl-skin';
        s.textContent = SKIN;
        d.head.appendChild(s);
      }
    } catch (_) { /* cross-origin — leave as is */ }
  };
  document.addEventListener('DOMContentLoaded', () => {
    document.querySelectorAll('iframe[data-arch-src]').forEach((f) => {
      f.addEventListener('load', () => skin(f));
      skin(f);
    });
    sync();
    new MutationObserver(sync).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
  });
})();`,
        },
      ],
      social: [
        { icon: 'github', label: 'GitHub', href: 'https://github.com/nightBaker/fleans' },
      ],
      // Ordered by the reader's question: run it, configure it, use it. Rule: docs/conventions/documentation.md.
      sidebar: [
        {
          label: 'Start here',
          items: [
            { label: 'Introduction', slug: 'guides/introduction' },
            { label: 'Quick Start', slug: 'guides/quick-start' },
          ],
        },
        {
          label: 'Run',
          items: [
            { label: 'Choose how to run it', slug: 'reference/self-hosting' },
            { label: 'Docker Compose', slug: 'guides/self-host-docker-compose' },
            { label: 'Kubernetes (Helm)', slug: 'guides/self-host-helm' },
            { label: 'Other platforms (ECS, VMs, Docker)', slug: 'reference/deployment' },
            { label: 'Layout: one PostgreSQL', slug: 'guides/topology-single-postgres' },
            { label: 'Layout: scalable', slug: 'guides/topology-scalable' },
            { label: 'Upgrading', slug: 'guides/upgrading' },
          ],
        },
        {
          label: 'Configure',
          items: [
            { label: 'Settings', slug: 'reference/configuration' },
            { label: 'Sign-in (authentication)', slug: 'reference/authentication' },
            { label: 'Roles (authorization)', slug: 'reference/authorization' },
            { label: 'Database', slug: 'reference/persistence' },
            { label: 'Streaming providers', slug: 'reference/streaming' },
            { label: 'Logs, metrics and traces', slug: 'guides/configuring-observability' },
            { label: 'Deploy approvals and environments', slug: 'guides/deployments' },
          ],
        },
        {
          label: 'Use',
          items: [
            {
              label: 'Model a process',
              items: [
                { label: 'Choose a task type and gateway', slug: 'guides/choosing-elements' },
                { label: 'Service tasks', slug: 'guides/service-tasks' },
                { label: 'User tasks', slug: 'guides/user-tasks' },
                { label: 'Gateways, timers and signals', slug: 'guides/gateways-and-conditions' },
                { label: 'Messages', slug: 'guides/message-correlation' },
                { label: 'Variables and scope', slug: 'guides/variables-and-scope' },
                { label: 'Error handling', slug: 'guides/error-handling' },
                { label: 'Call activities and sub-processes', slug: 'guides/call-activities-and-subprocesses' },
                { label: 'Multi-instance activities', slug: 'guides/multi-instance-activities' },
                { label: 'Test before you deploy', slug: 'guides/testing-processes' },
              ],
            },
            {
              label: 'Admin UI',
              items: [
                { label: 'BPMN editor', slug: 'guides/editor' },
                { label: 'Workflows and instances', slug: 'guides/instances' },
                { label: 'Events page', slug: 'guides/events-page' },
                { label: 'Instance migration', slug: 'guides/instance-migration' },
                { label: 'Knowledge tab', slug: 'guides/knowledge' },
                { label: 'Interface language', slug: 'guides/language' },
                { label: 'Interface theme', slug: 'guides/theme' },
              ],
            },
            {
              label: 'Connect your systems',
              items: [
                { label: 'REST API', slug: 'reference/api' },
                { label: 'External workers (gRPC)', slug: 'guides/external-workers' },
                { label: 'Lifecycle events (gRPC)', slug: 'guides/lifecycle-events' },
                { label: 'Deploy BPMN from git', slug: 'guides/gitops' },
                { label: 'MCP server', slug: 'reference/mcp-server' },
              ],
            },
            {
              label: 'Add your own task types',
              collapsed: true,
              items: [
                { label: 'How custom tasks work', slug: 'concepts/custom-tasks' },
                { label: 'Write a custom task', slug: 'guides/writing-custom-tasks' },
                { label: 'Host a worker', slug: 'guides/custom-worker-host' },
                { label: 'JavaScript script tasks', slug: 'guides/javascript-script-tasks' },
                { label: 'Migrate Camunda 7 external tasks', slug: 'guides/camunda-external-tasks' },
              ],
            },
          ],
        },
        {
          label: 'Operate',
          items: [
            { label: 'Common issues', slug: 'reference/troubleshooting-common-issues' },
            { label: 'Logs and debugging', slug: 'reference/troubleshooting-logs-debugging' },
            { label: 'Backup and restore', slug: 'guides/backup-restore' },
            { label: 'High availability', slug: 'reference/high-availability' },
            { label: 'Performance tuning', slug: 'reference/troubleshooting-performance-tuning' },
            { label: 'Load testing', slug: 'reference/load-testing' },
          ],
        },
        {
          label: 'Reference',
          items: [
            { label: 'BPMN support', slug: 'concepts/bpmn-support' },
            {
              label: 'BPMN elements',
              autogenerate: { directory: 'concepts/activities' },
            },
            { label: 'Metrics, logs and traces catalog', slug: 'reference/observability' },
            { label: 'Assistant backend contract', slug: 'reference/assistant-backend-contract' },
            { label: 'Versioning and support', slug: 'reference/versioning-and-support' },
          ],
        },
        {
          label: 'Background',
          collapsed: true,
          items: [
            { label: 'What is BPMN?', slug: 'concepts/bpmn-overview' },
            { label: 'Architecture', slug: 'concepts/architecture' },
            { label: 'Glossary', slug: 'concepts/glossary' },
            { label: 'Road to 1.0.0', slug: 'roadmap/v1' },
          ],
        },
      ],
      components: {
        Footer: './src/components/Footer.astro',
        Header: './src/components/Header.astro',
        Hero: './src/components/Hero.astro',
        ThemeSelect: './src/components/ThemeSelect.astro',
      },
      // Code frames follow the site tokens (custom.css) so they flip with the theme.
      expressiveCode: {
        styleOverrides: {
          borderRadius: '0.625rem',
          borderColor: 'var(--fl-stroke)',
          codeFontFamily: "'JetBrains Mono', ui-monospace, monospace",
          codeFontSize: '0.875rem',
          codeBackground: 'var(--fl-surface-2)',
          uiFontFamily: "'Geist Sans', ui-sans-serif, system-ui, sans-serif",
          frames: {
            shadowColor: 'transparent',
            editorTabBarBackground: 'var(--fl-surface-3)',
            editorTabBarBorderBottomColor: 'var(--fl-stroke)',
            editorActiveTabBackground: 'var(--fl-surface-2)',
            editorActiveTabIndicatorTopColor: 'var(--fl-blue)',
            editorActiveTabIndicatorBottomColor: 'transparent',
            terminalTitlebarBackground: 'var(--fl-surface-3)',
            terminalTitlebarBorderBottomColor: 'var(--fl-stroke)',
            terminalBackground: 'var(--fl-surface-2)',
          },
        },
      },
      customCss: ['./src/styles/custom.css'],
    }),
  ],
});
