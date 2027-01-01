const form = document.querySelector('#account');
const signedIn = document.querySelector('#signed-in');
const message = document.querySelector('#message');
const logout = document.querySelector('#logout');

function showUser(user) {
  form.hidden = Boolean(user);
  signedIn.hidden = !user;
  document.querySelector('#username').textContent = user?.username ?? '';
  message.textContent = user ? 'Welcome.' : 'Sign in or create an account.';
}

async function refreshSession() {
  const response = await fetch('/session');
  if (!response.ok) throw new Error('Session unavailable.');
  showUser((await response.json()).user);
}

async function post(path, body) {
  const response = await fetch(path, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body),
  });
  const result = await response.json();
  if (!response.ok) throw new Error(result.error);
}

form.addEventListener('submit', async event => {
  event.preventDefault();
  const path = event.submitter?.value ?? '/login';
  const values = Object.fromEntries(new FormData(form));
  const buttons = [...form.querySelectorAll('button')];
  buttons.forEach(button => { button.disabled = true; });
  try {
    await post(path, values);
    form.reset();
    if (path === '/register') message.textContent = 'Account created. Sign in.';
    else await refreshSession();
  } catch (error) {
    message.textContent = error.message || 'Connection unavailable.';
  } finally {
    buttons.forEach(button => { button.disabled = false; });
  }
});

logout.addEventListener('click', async () => {
  logout.disabled = true;
  try {
    await post('/logout');
    await refreshSession();
  } catch (error) {
    message.textContent = error.message || 'Connection unavailable.';
  } finally {
    logout.disabled = false;
  }
});

refreshSession().catch(() => { message.textContent = 'Connection unavailable. Reconnect and reload to sign in.'; });
if ('serviceWorker' in navigator) {
  navigator.serviceWorker.register('/sw.js').catch(() => { console.warn('Offline shell unavailable.'); });
}
