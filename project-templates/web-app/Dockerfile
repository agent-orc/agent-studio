FROM node:22-alpine@sha256:4e5e4d771c83a7427bf92fa7706b43a3bb0e0374ff2583319a4af2e46e05e694
WORKDIR /app
COPY package*.json ./
RUN npm ci --omit=dev
COPY server.mjs auth.mjs db.mjs pwa.mjs ./
COPY migrations migrations
COPY public public
ENV PORT=3000 NODE_ENV=production
USER node
EXPOSE 3000
HEALTHCHECK CMD node -e "fetch('http://127.0.0.1:3000/readyz').then(r=>process.exit(r.ok?0:1)).catch(()=>process.exit(1))"
CMD ["node", "server.mjs"]
