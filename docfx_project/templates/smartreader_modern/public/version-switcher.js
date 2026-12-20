// Version switcher: renders a dropdown in the navbar listing all published
// documentation versions. The inventory is fetched at runtime from
// /versions.json at the site root, so even frozen archived pages always
// offer the current release without needing to be rebuilt.
// versions.json is an array of { "name": ..., "path": ... }; the first
// entry describes the site root, the others archived version directories.
(async function () {
  let versions;
  try {
    const response = await fetch('/versions.json');
    if (!response.ok) return;
    versions = await response.json();
  } catch {
    return;
  }
  if (!Array.isArray(versions) || versions.length === 0) return;

  const path = location.pathname;
  // archived versions live in path-prefixed directories such as /0.12/;
  // anything else is the root, described by the first entry
  const current = versions.find(v => v.path !== '/' && path.startsWith(v.path)) || versions[0];

  const wrapper = document.createElement('div');
  wrapper.className = 'dropdown ms-2';
  wrapper.id = 'version-switcher';

  const button = document.createElement('button');
  button.className = 'btn btn-sm btn-outline-secondary dropdown-toggle';
  button.type = 'button';
  button.setAttribute('data-bs-toggle', 'dropdown');
  button.setAttribute('aria-expanded', 'false');
  button.textContent = current.name;

  const menu = document.createElement('ul');
  menu.className = 'dropdown-menu';
  for (const v of versions) {
    const li = document.createElement('li');
    const a = document.createElement('a');
    a.className = 'dropdown-item' + (v === current ? ' active' : '');
    a.href = v.path;
    a.textContent = v.name;
    if (v === current) a.setAttribute('aria-current', 'true');
    li.appendChild(a);
    menu.appendChild(li);
  }

  wrapper.appendChild(button);
  wrapper.appendChild(menu);

  const brand = document.querySelector('.navbar-brand');
  if (brand) brand.after(wrapper);
})();
