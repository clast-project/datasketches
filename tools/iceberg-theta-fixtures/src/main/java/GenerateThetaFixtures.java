import java.nio.ByteBuffer;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import org.apache.datasketches.memory.Memory;
import org.apache.datasketches.theta.CompactSketch;
import org.apache.datasketches.theta.SetOperationBuilder;
import org.apache.datasketches.theta.Sketch;
import org.apache.datasketches.theta.UpdateSketch;
import org.apache.datasketches.common.Family;
import org.apache.iceberg.IcebergBuild;
import org.apache.iceberg.inmemory.InMemoryOutputFile;
import org.apache.iceberg.puffin.Blob;
import org.apache.iceberg.puffin.Puffin;
import org.apache.iceberg.puffin.PuffinWriter;
import org.apache.iceberg.puffin.StandardBlobTypes;
import org.apache.iceberg.types.Conversions;
import org.apache.iceberg.types.Types;

/**
 * Writes Puffin files with {@code apache-datasketches-theta-v1} blobs, built the way Iceberg's
 * Spark {@code ThetaSketchAgg} builds them. Mirrors the cases of the proposed Iceberg fixture
 * generator (apache/iceberg#19469, {@code TestThetaSketchFixtures}) so these files can be swapped
 * for the official ones once they are published.
 *
 * <p>The aggregate methods below copy {@code ThetaSketchAgg} (Spark 4.2) without Spark: an Alpha
 * update sketch per partition, fed each value's Iceberg single-value binary encoding, serialized
 * as a compact sketch, then merged pairwise through a fresh default union.
 */
public final class GenerateThetaFixtures {
  private static final int FIELD_ID = 1;
  private static final long SNAPSHOT_ID = 1L;
  private static final long SEQUENCE_NUMBER = 1L;

  private record Case(String fileName, long[][] partitionRanges) {}

  private static final List<Case> CASES =
      List.of(
          new Case("empty", new long[][] {{0, 0}}),
          new Case("single-item", new long[][] {{0, 1}}),
          new Case("exact-mode", new long[][] {{0, 1_000}}),
          new Case("estimation-mode", new long[][] {{0, 100_000}}),
          new Case(
              "merged-estimation-mode",
              new long[][] {{0, 40_000}, {20_000, 60_000}, {40_000, 80_000}, {60_000, 100_000}}));

  public static void main(String[] args) throws Exception {
    if (args.length != 1) {
      throw new IllegalArgumentException("usage: GenerateThetaFixtures <output-dir>");
    }
    Path outputDir = Paths.get(args[0]);
    Files.createDirectories(outputDir);

    for (Case c : CASES) {
      byte[] sketchBytes = aggregate(c.partitionRanges());
      Sketch sketch = CompactSketch.wrap(Memory.wrap(sketchBytes));

      Blob blob =
          new Blob(
              StandardBlobTypes.APACHE_DATASKETCHES_THETA_V1,
              List.of(FIELD_ID),
              SNAPSHOT_ID,
              SEQUENCE_NUMBER,
              ByteBuffer.wrap(sketchBytes),
              null,
              Map.of("ndv", String.valueOf((long) sketch.getEstimate())));

      InMemoryOutputFile outputFile = new InMemoryOutputFile();
      try (PuffinWriter writer =
          Puffin.write(outputFile).createdBy(IcebergBuild.fullVersion()).build()) {
        writer.add(blob);
      }

      Path out = outputDir.resolve(c.fileName() + ".puffin");
      Files.write(out, outputFile.toByteArray());
      System.out.printf(
          "%-26s empty=%-5b estimation=%-5b retained=%-5d estimate=%.1f%n",
          out.getFileName(),
          sketch.isEmpty(),
          sketch.isEstimationMode(),
          sketch.getRetainedEntries(),
          sketch.getEstimate());
    }
  }

  private static byte[] aggregate(long[][] partitionRanges) {
    List<byte[]> partials = new ArrayList<>();
    for (long[] range : partitionRanges) {
      Sketch buffer = createAggregationBuffer();
      for (long value = range[0]; value < range[1]; value++) {
        buffer = update(buffer, value);
      }
      partials.add(toBytes(buffer));
    }

    Sketch buffer = createAggregationBuffer();
    for (byte[] partial : partials) {
      buffer = merge(buffer, CompactSketch.wrap(Memory.wrap(partial)));
    }
    return toBytes(buffer);
  }

  private static Sketch createAggregationBuffer() {
    return UpdateSketch.builder().setFamily(Family.ALPHA).build();
  }

  private static Sketch update(Sketch buffer, long value) {
    ByteBuffer bytes = Conversions.toByteBuffer(Types.LongType.get(), value);
    ((UpdateSketch) buffer).update(bytes);
    return buffer;
  }

  private static Sketch merge(Sketch buffer, Sketch input) {
    return new SetOperationBuilder().buildUnion().union(buffer, input);
  }

  private static byte[] toBytes(Sketch sketch) {
    return sketch.compact().toByteArray();
  }
}
