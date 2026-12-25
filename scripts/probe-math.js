// Probe: single-shape isolation for region formation
function t_math_loop() {
  var i = 0, s = 0;
  while (i < 100000) { s = s + Math.sin(i) + Math.sqrt(i); i = i + 1; }
  return s;
}
print(t_math_loop());
