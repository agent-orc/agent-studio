## Before and after pictures

Apply this section only when your change alters what a person sees in the interface.

1. Capture each changed view before your change and again after it, at the same width and in the same theme. Store both under the results directory of this run. Name them by view, stage, width and theme, for example `board/before-1440-light.png` and `board/after-1440-light.png`. A view that is new has no before picture and no pair.
2. Write `picture-pairs.json` at the top of the results directory:

   ```json
   {
     "pairs": [
       {
         "view": "Board",
         "width": 1440,
         "theme": "light",
         "before": "results/board/before-1440-light.png",
         "after": "results/board/after-1440-light.png",
         "marks": [
           {
             "number": 1,
             "rect": { "x": 62, "y": 4, "width": 20, "height": 8 },
             "before": "The filter was hidden in a menu.",
             "after": "The filter is visible in the header."
           }
         ]
       }
     ]
   }
   ```

- Every path starts with `results/` and names a picture you delivered. `theme` is `light` or `dark`. View, width and theme together appear once.
- Give each pair up to four marks, numbered from 1. `rect` is in percent of the picture and stays inside it. Each text has 1 to 80 characters and says what a person saw there before and sees there now. Open both pictures and check that every rectangle covers the changed place.
- The server ignores the whole file when one entry is invalid, and names the reason in the log of the card.
