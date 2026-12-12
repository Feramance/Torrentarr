import { act, render, screen } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { LidarrArtistDetailBody } from "../../components/arr/LidarrArtistDetailBody";
import { STATISTICS_UPDATED } from "../../hooks/useStatisticsUpdates";
import * as api from "../../api/client";

vi.mock("../../api/client", async (original) => ({
  ...(await original<typeof import("../../api/client")>()),
  getLidarrArtistDetail: vi.fn(),
}));

it("refreshes open artist statistics on database changes and retains them on failure", async () => {
  vi.mocked(api.getLidarrArtistDetail)
    .mockResolvedValueOnce({
      category: "music",
      counts: { available: 0, monitored: 0 },
      artist: { id: 1, name: "Artist", albumCount: 7 },
      albums: [
        {
          album: {
            id: 5,
            title: "Album",
            hasFile: true,
            qualityProfileName: "Lossless",
            customFormatScore: 200,
            minCustomFormatScore: 50,
            customFormatNames: ["FLAC"],
          },
          tracks: [],
          totals: { available: 1, monitored: 1 },
        },
      ],
    })
    .mockResolvedValueOnce({
      category: "music",
      counts: { available: 0, monitored: 0 },
      artist: { id: 1, name: "Artist", albumCount: 9 },
      albums: [
        {
          album: {
            id: 5,
            title: "Album",
            hasFile: true,
            qualityProfileName: "Lossless",
            customFormatScore: 200,
            minCustomFormatScore: 50,
            customFormatNames: [],
          },
          tracks: [],
          totals: { available: 1, monitored: 1 },
        },
      ],
    })
    .mockRejectedValueOnce(new Error("Temporarily offline"));
  render(<LidarrArtistDetailBody category="music" artistId={1} />);
  await screen.findByText("7");
  expect(screen.getByText("Lossless")).toBeInTheDocument();
  expect(screen.getByText("FLAC")).toBeInTheDocument();
  expect(screen.getByText("200")).toBeInTheDocument();
  act(() => window.dispatchEvent(new Event(STATISTICS_UPDATED)));
  await screen.findByText("9");
  expect(screen.getByText("None matched")).toBeInTheDocument();
  act(() => window.dispatchEvent(new Event(STATISTICS_UPDATED)));
  await screen.findByText(/Temporarily offline/);
  expect(screen.getByText("9")).toBeInTheDocument();
  expect(screen.getByText("Artist", { selector: "dd" })).toBeInTheDocument();
});
