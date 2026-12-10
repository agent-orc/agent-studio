const state = document.querySelector('#state');
const cards = [...document.querySelectorAll('#entries article')];
const count = document.querySelector('#count');
const empty = document.querySelector('#empty');

function update() {
  let visible = 0;
  for (const card of cards) {
    card.hidden = state.value !== 'all' && card.dataset.state !== state.value;
    if (!card.hidden) visible++;
  }
  count.textContent = `${visible} ${visible === 1 ? 'entry' : 'entries'}`;
  empty.hidden = visible > 0;
}

state.addEventListener('change', update);
update();
