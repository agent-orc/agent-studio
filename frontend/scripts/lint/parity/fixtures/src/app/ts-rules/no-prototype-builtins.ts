export const bad = (o: object): boolean => o.hasOwnProperty('a');
export const good = (o: object): boolean => Object.prototype.hasOwnProperty.call(o, 'a');
