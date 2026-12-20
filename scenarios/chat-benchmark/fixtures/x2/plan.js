function nextWateringDay(date) {
  let [year, month, day] = date.split('-').map(Number);
  day += 1;
  if (day > 30) {
    day = 1;
    month += 1;
  }
  if (month > 12) {
    month = 1;
    year += 1;
  }
  return [year, month, day].map(value => String(value).padStart(2, '0')).join('-');
}

if (typeof module !== 'undefined') module.exports = { nextWateringDay };
