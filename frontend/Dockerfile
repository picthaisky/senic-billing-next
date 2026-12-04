# ──────────────────────────────────────────────
# Build Stage (Node.js & Vite)
# ──────────────────────────────────────────────
FROM node:22-alpine AS build
WORKDIR /app

# Install dependencies first for better layer caching
COPY package.json package-lock.json ./
RUN npm ci

# Copy the rest of the code and build
COPY . .
RUN npm run build

# ──────────────────────────────────────────────
# Runtime Stage (Nginx)
# ──────────────────────────────────────────────
# Pinned: nginx:alpine moves under a release without a commit. 1.31 is what nginx:alpine
# was on 3 Dec 2026 (the same image), so pinning changed nothing that runs.
FROM nginx:1.31-alpine

# Remove default nginx static assets
RUN rm -rf /usr/share/nginx/html/*

# Copy built static files from build stage
COPY --from=build /app/dist /usr/share/nginx/html

# Copy custom nginx configuration (for reverse proxying to backend)
COPY nginx.conf /etc/nginx/conf.d/default.conf

EXPOSE 80

CMD ["nginx", "-g", "daemon off;"]
