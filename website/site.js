// Directory URLs work on a static host, but file browsers list their contents.
if (location.protocol === 'file:') {
  for (const link of document.links) {
    if (link.protocol === 'file:' && link.pathname.endsWith('/')) {
      link.pathname += 'index.html';
    }
  }
}

const languageMenu = document.querySelector('.language');

document.addEventListener('click', (event) => {
  if (!languageMenu.contains(event.target)) languageMenu.open = false;
});

document.addEventListener('keydown', (event) => {
  if (event.key === 'Escape' && languageMenu.open) {
    languageMenu.open = false;
    languageMenu.querySelector('summary').focus();
  }
});

languageMenu.addEventListener('click', (event) => {
  const link = event.target.closest('a');
  if (link && location.hash) link.hash = location.hash;
});

// Only the same-origin edge or reverse proxy determines the visitor region.
async function showRegionalLinks() {
  if (!['http:', 'https:'].includes(location.protocol)) return;
  try {
    const response = await fetch('/cdn-cgi/trace', {
      cache: 'no-store', credentials: 'omit', redirect: 'error',
      signal: AbortSignal.timeout(2500),
    });
    if (response.ok && /^loc=CN$/m.test(await response.text())) {
      document.querySelectorAll('[data-cn]').forEach(link => { link.hidden = false; });
    }
  } catch {
    // Keep the default links when region detection is unavailable.
  }
}

showRegionalLinks();
