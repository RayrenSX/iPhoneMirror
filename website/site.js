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
