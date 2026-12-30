const menu = document.querySelector('.menu');
const header = document.querySelector('header');

function closeMenu() {
  menu.setAttribute('aria-expanded', 'false');
}

menu.hidden = false;
menu.addEventListener('click', () => {
  const open = menu.getAttribute('aria-expanded') !== 'true';
  menu.setAttribute('aria-expanded', String(open));
});
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && menu.getAttribute('aria-expanded') === 'true') {
    closeMenu();
    menu.focus();
  }
});
document.addEventListener('focusin', event => {
  if (!header.contains(event.target)) closeMenu();
});
document.addEventListener('click', event => {
  if (!menu.contains(event.target)) closeMenu();
});

const preview = document.querySelector('dialog');
const image = preview.querySelector('img');
const zoom = preview.querySelector('.zoom');
const size = preview.querySelector('.size');

function setZoom(enlarged) {
  zoom.classList.toggle('enlarged', enlarged);
  size.textContent = enlarged ? 'Fit to screen' : 'Zoom in';
  zoom.scrollTo(0, 0);
}

size.addEventListener('click', () => setZoom(!zoom.classList.contains('enlarged')));
for (const link of document.querySelectorAll('.shot, [data-preview]')) {
  link.addEventListener('click', event => {
    if (!preview.showModal || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    image.src = link.href;
    image.alt = link.dataset.preview || link.querySelector('img').alt;
    preview.showModal();
    setZoom(link.matches('.shot') && window.matchMedia('(max-width: 780px)').matches);
  });
}
preview.addEventListener('click', event => {
  if (event.target === preview) preview.close();
});
