document.querySelector('form').addEventListener('submit', event => {
  event.preventDefault();
  const last = document.querySelector('#last').value;
  document.querySelector('output').textContent = nextWateringDay(last);
});
